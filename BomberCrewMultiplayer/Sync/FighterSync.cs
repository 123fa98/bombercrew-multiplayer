using System;
using System.Collections.Generic;
using System.Reflection;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Coop
{
    /// <summary>
    /// v1.6.0: host-authoritative enemy aircraft roster.
    ///
    /// Before this the guest only received a partial "here are my fighters' positions"
    /// list and mapped it onto whatever fighters the guest's OWN mission scripts had
    /// spawned:
    ///   * a fighter the host had but the guest never spawned (a later wave, an out-of-
    ///     bounds wave, an endless wave, a DLC ace, a launched V1/V2, ...) was never
    ///     created on the guest ("if (best &lt; 0) continue");
    ///   * a fighter the host had already destroyed simply vanished from the host's list,
    ///     so the guest kept flying its own copy ("ghost") until the guest happened to
    ///     kill it locally;
    ///   * a fighter only the guest had spawned kept flying on the guest;
    ///   * the guest's copies kept running their own AI (FighterAI + FighterDynamics
    ///     move the transform in FixedUpdate), so between two 5 Hz snapshots they flew
    ///     their own way and always faced their own heading.
    /// The result was "投弹时双方视角敌机不同": different numbers, types, positions and
    /// headings of enemy aircraft on the two screens.
    ///
    /// Now the HOST publishes its complete active-fighter roster every state packet
    /// (stable id + fighter type id + bomber-local position + world rotation). The
    /// guest mirrors it exactly:
    ///   * every host fighter gets a local "puppet" instance of the SAME prefab
    ///     (FighterCoordinator.GetFighterForId(typeId), so DLC fighters / aces / V1 /
    ///     V2 / Ba 349 etc. work too);
    ///   * a puppet's own FighterAI / self-moving dynamics are disabled, it is driven
    ///     only from the host's data (position extrapolated between packets, heading
    ///     slerped) in LateUpdate;
    ///   * host fighters missing from the roster are removed on the guest (with the
    ///     same explosion effect), i.e. a kill by the host shows up on both screens;
    ///   * every other FighterPlane in the guest's world (spawned by the guest's own
    ///     mission scripts: waves, out-of-bounds fighters, endless waves, a different
    ///     random ace, locally launched rockets, ...) is deactivated, so the guest sees
    ///     exactly the host's set of enemy aircraft - nothing more, nothing less.
    ///
    /// Wire compatibility: the roster block is APPENDED after the legacy fighter
    /// section of the state packet (same StateSync VERSION 5). An older guest simply
    /// ignores the trailing bytes; a newer guest talking to an older host finds no
    /// roster block and keeps the old soft matching. No protocol bump is needed.
    ///
    /// Roster block layout (after the legacy fighter section):
    ///   [byte 0x52 magic][byte 1 version][byte count 0..64]
    ///   count x { [uint hostId][str fighterTypeId][float lx ly lz][float qx qy qz qw][byte flags] }
    /// </summary>
    internal static class FighterSync
    {
        public const byte RosterMagic = 0x52;
        public const byte RosterVersion = 1;
        public const int MaxRoster = 64;

        // ---- diagnostics (F8 / CoopDiag.txt) ----
        public static int RosterPackets;      // guest: roster blocks applied
        public static int RosterEntries;      // guest: entries received (sum)
        public static int PuppetsCreated;     // guest: mirror instances created
        public static int PuppetsDestroyed;   // guest: mirror instances removed
        public static int LocalRetired;       // guest: locally spawned fighters hidden
        public static int LastRosterCount;    // guest: count in the last roster

        public static int PuppetsAlive
        {
            get
            {
                int n = 0;
                try
                {
                    foreach (var kv in _puppets)
                        if (kv.Value != null && kv.Value.Plane != null) n++;
                }
                catch { }
                return n;
            }
        }

        public static bool MirrorActive { get { return _mirrorActive; } }

        /// <summary>True on a guest that is currently mirroring a v1.6.0 host's roster:
        /// the guest's own mission scripts must not spawn fighters / launch rockets /
        /// pick aces any more - everything comes from the host's roster. Never true on
        /// the host, offline, or with an older host (legacy behaviour stays intact).</summary>
        public static bool SuppressLocalSpawns
        {
            get
            {
                try
                {
                    CoopPlugin p = CoopPlugin.Local;
                    return _mirrorActive && p != null && p.IsOnline && !p.IsHost;
                }
                catch { return false; }
            }
        }

        // ------------------------------------------------------------------
        // host side: build the roster block
        // ------------------------------------------------------------------
        private struct RosterEntry
        {
            public uint Id;
            public string TypeId;
            public Vector3 Local;
            public Quaternion Rot;
            public byte Flags;
        }

        private static readonly List<RosterEntry> _entries = new List<RosterEntry>(MaxRoster);
        private static Dictionary<int, uint> _hostIds = new Dictionary<int, uint>();
        private static Dictionary<int, uint> _hostIdsNext = new Dictionary<int, uint>();
        private static uint _nextHostId = 1;
        private static string _hostScene = "";
        private static FieldInfo _typesField;
        private static bool _typesFieldTried;

        public static void BuildRoster(PayloadWriter w, GameObject bomber)
        {
            _entries.Clear();
            try
            {
                string scene = "";
                try { scene = SceneManager.GetActiveScene().name; } catch { }
                if (scene != _hostScene)
                {
                    _hostScene = scene;
                    _hostIds.Clear();
                    _hostIdsNext.Clear();
                }

                var coord = Singleton<FighterCoordinator>.Instance;
                var fighters = coord != null ? coord.GetAllFighters() : null;
                if (fighters != null && bomber != null)
                {
                    for (int i = 0; i < fighters.Count && _entries.Count < MaxRoster; i++)
                    {
                        FighterPlane fp = fighters[i];
                        if (fp == null) continue;
                        int iid = fp.GetInstanceID();
                        uint id;
                        if (!_hostIds.TryGetValue(iid, out id))
                        {
                            id = _nextHostId++;
                            if (_nextHostId == 0) _nextHostId = 1;
                            if (id == 0) id = _nextHostId++;
                        }
                        _hostIdsNext[iid] = id;

                        RosterEntry e;
                        e.Id = id;
                        e.TypeId = FighterTypeId(fp, coord);
                        e.Local = bomber.transform.InverseTransformPoint(fp.transform.position);
                        e.Rot = fp.transform.rotation;
                        bool dead = false;
                        try { dead = fp.IsDestroyed(); } catch { }
                        e.Flags = dead ? (byte)1 : (byte)0;
                        _entries.Add(e);
                    }
                }
            }
            catch
            {
                _entries.Clear();
            }

            // Swap the id maps so fighters that no longer exist are pruned.
            var tmp = _hostIds;
            _hostIds = _hostIdsNext;
            _hostIdsNext = tmp;
            _hostIdsNext.Clear();

            w.Byte(RosterMagic);
            w.Byte(RosterVersion);
            w.Byte((byte)_entries.Count);
            for (int i = 0; i < _entries.Count; i++)
            {
                RosterEntry e = _entries[i];
                w.UInt(e.Id);
                w.Str(e.TypeId ?? "");
                w.Float(e.Local.x); w.Float(e.Local.y); w.Float(e.Local.z);
                w.Float(e.Rot.x); w.Float(e.Rot.y); w.Float(e.Rot.z); w.Float(e.Rot.w);
                w.Byte(e.Flags);
            }
        }

        /// <summary>Map a live host fighter instance to the coordinator's fighter id
        /// (m_fighterTypePrefabsTotal: base prefabs + DLC extra fighters). Instances are
        /// clones named "&lt;prefab&gt;(Clone)"; exact name first, then prefix.</summary>
        private static string FighterTypeId(FighterPlane fp, FighterCoordinator coord)
        {
            try
            {
                if (!_typesFieldTried)
                {
                    _typesFieldTried = true;
                    try { _typesField = AccessTools.Field(typeof(FighterCoordinator), "m_fighterTypePrefabsTotal"); } catch { }
                }
                if (_typesField == null || coord == null) return "";
                var list = _typesField.GetValue(coord) as List<FighterCoordinator.FighterType>;
                if (list == null) return "";
                string n = fp.name ?? "";
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        FighterCoordinator.FighterType t = list[i];
                        if (t == null || t.m_prefab == null) continue;
                        string pn = t.m_prefab.name ?? "";
                        if (pn.Length == 0) continue;
                        bool hit = pass == 0
                            ? (n == pn + "(Clone)" || n == pn)
                            : n.StartsWith(pn, StringComparison.Ordinal);
                        if (hit) return t.m_fighterId ?? "";
                    }
                }
            }
            catch { }
            return "";
        }

        // ------------------------------------------------------------------
        // guest side: mirror puppets
        // ------------------------------------------------------------------
        private sealed class Puppet
        {
            public FighterPlane Plane;
            public string TypeId;
            public Vector3 TargetPos;
            public Vector3 Vel;
            public Quaternion TargetRot;
            public float TargetTime;
        }

        private static readonly Dictionary<uint, Puppet> _puppets = new Dictionary<uint, Puppet>();
        private static readonly Dictionary<int, uint> _puppetByInstance = new Dictionary<int, uint>();
        private static readonly HashSet<int> _retiredIds = new HashSet<int>();
        private static readonly HashSet<uint> _seen = new HashSet<uint>();
        private static readonly List<uint> _remove = new List<uint>();
        private static readonly List<FighterPlane> _all = new List<FighterPlane>();
        private static bool _mirrorActive;
        private static string _scene = "";
        private static FieldInfo _explodeField;
        private static bool _explodeFieldTried;
        private static FieldInfo _aiStateField;
        private static bool _aiStateFieldTried;
        private static FieldInfo _aceObjectiveField;
        private static FieldInfo _aceDestroyedField;
        private static bool _aceFieldsTried;

        public static bool IsPuppet(FighterPlane fp)
        {
            if (fp == null) return false;
            try { return _puppetByInstance.ContainsKey(fp.GetInstanceID()); } catch { return false; }
        }

        /// <summary>Guest: parse and apply the roster block appended to a state packet.</summary>
        public static void ApplyRoster(GameObject bomber, PayloadReader r)
        {
            try
            {
                byte magic = r.Byte();
                if (magic != RosterMagic) return;
                byte ver = r.Byte();
                if (ver != RosterVersion) return;
                int n = r.Byte();
                if (n > MaxRoster) n = MaxRoster;
                float now = Time.time;
                _seen.Clear();

                for (int i = 0; i < n; i++)
                {
                    uint id = r.UInt();
                    string typeId = r.Str();
                    Vector3 local = new Vector3(r.Float(), r.Float(), r.Float());
                    Quaternion rot = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
                    byte flags = r.Byte();
                    if (id == 0) continue;
                    _seen.Add(id);
                    if (bomber == null) continue;
                    Vector3 world = bomber.transform.TransformPoint(local);

                    Puppet ps;
                    if (_puppets.TryGetValue(id, out ps) && (ps == null || ps.Plane == null))
                    {
                        _puppets.Remove(id);
                        ps = null;
                    }
                    if (ps != null && !string.IsNullOrEmpty(typeId) && ps.TypeId != typeId)
                    {
                        // The host id now refers to a different aircraft type: rebuild.
                        RemovePuppet(id, ps, false);
                        ps = null;
                    }
                    if (ps == null)
                    {
                        ps = CreatePuppet(id, typeId, world, rot, now);
                        if (ps == null) continue;
                        _puppets[id] = ps;
                    }
                    else
                    {
                        float dt = now - ps.TargetTime;
                        if (dt > 0.004f)
                        {
                            Vector3 v = (world - ps.TargetPos) / dt;
                            if (v.sqrMagnitude > 250f * 250f) v = Vector3.zero;   // teleport / respawn
                            ps.Vel = Vector3.Lerp(ps.Vel, v, 0.65f);
                        }
                        Vector3 cur = ps.Plane.transform.position;
                        if ((world - cur).sqrMagnitude > 300f * 300f)
                        {
                            // First packet after a hitch / join: jump instead of gliding across the sky.
                            ps.Vel = Vector3.zero;
                            try { ps.Plane.transform.position = world; } catch { }
                        }
                        ps.TargetPos = world;
                        ps.TargetRot = rot;
                        ps.TargetTime = now;
                    }
                }

                // Host fighters that are gone from the roster were destroyed / left on the host.
                _remove.Clear();
                foreach (var kv in _puppets)
                    if (!_seen.Contains(kv.Key)) _remove.Add(kv.Key);
                for (int i = 0; i < _remove.Count; i++)
                {
                    Puppet ps;
                    if (_puppets.TryGetValue(_remove[i], out ps)) RemovePuppet(_remove[i], ps, true);
                }

                _mirrorActive = true;
                LastRosterCount = n;
                RosterPackets++;
                RosterEntries += n;
            }
            catch { }
        }

        private static Puppet CreatePuppet(uint id, string typeId, Vector3 world, Quaternion rot, float now)
        {
            GameObject go = null;
            try
            {
                var coord = Singleton<FighterCoordinator>.Instance;
                if (coord == null) return null;
                GameObject prefab = null;
                try { prefab = coord.GetFighterForId(typeId ?? ""); } catch { }
                if (prefab == null) return null;
                go = UnityEngine.Object.Instantiate(prefab);
                if (go == null) return null;
                go.transform.parent = null;
                go.transform.localScale = prefab.transform.localScale;
                go.transform.position = world;
                go.transform.rotation = rot;
                FighterPlane fp = go.GetComponent<FighterPlane>();
                if (fp == null)
                {
                    UnityEngine.Object.Destroy(go);
                    return null;
                }

                // Pure host-driven puppet: no local AI, no self-moving dynamics, no local
                // weapons / ace bookkeeping. The transform is written only by LateTick.
                try
                {
                    // Use FighterPlane's own references: on some prefabs the AI / dynamics
                    // live on a child object, so GetComponent on the root could miss them.
                    FighterAI ai = fp.GetAI();
                    if (ai != null)
                    {
                        // Report as "engaged" so guest-side systems that key off
                        // FighterCoordinator.AreAnyFightersEngaged() (music, friendly
                        // spitfire targeting, mission tips, auto speed control) behave
                        // like the host while the host's fighters are on screen.
                        try
                        {
                            if (_aiStateField == null && !_aiStateFieldTried)
                            {
                                _aiStateFieldTried = true;
                                _aiStateField = AccessTools.Field(typeof(FighterAI), "m_currentState");
                            }
                            if (_aiStateField != null) _aiStateField.SetValue(ai, FighterAI.FighterState.KeepingRange);
                        }
                        catch { }
                        ai.enabled = false;
                    }
                }
                catch { }
                try
                {
                    FighterDynamics dyn = fp.GetDynamics();
                    if (dyn == null) dyn = go.GetComponentInChildren<FighterDynamics>(true);
                    // FighterDynamicsV2Rocket overrides FixedUpdate (flies up & fires
                    // V2_ESCAPED locally) - it must not run on a puppet. The base class
                    // (and FighterDynamicsNull, which only measures velocity) stay enabled
                    // but frozen so GetVelocity() reports zero for aiming.
                    if (dyn != null && dyn.GetType() != typeof(FighterDynamics) && !(dyn is FighterDynamicsNull)) dyn.enabled = false;
                }
                catch { }
                try
                {
                    FighterRocketLauncher[] launchers = go.GetComponentsInChildren<FighterRocketLauncher>(true);
                    for (int i = 0; i < launchers.Length; i++) if (launchers[i] != null) launchers[i].enabled = false;
                }
                catch { }
                try { AceFighterInMission ace = go.GetComponentInChildren<AceFighterInMission>(true); if (ace != null) ace.enabled = false; } catch { }
                try { fp.SetFromArea(null, false); } catch { }

                int iid = fp.GetInstanceID();
                var ps = new Puppet
                {
                    Plane = fp,
                    TypeId = typeId ?? "",
                    TargetPos = world,
                    TargetRot = rot,
                    TargetTime = now,
                    Vel = Vector3.zero
                };
                _puppetByInstance[iid] = id;
                _retiredIds.Remove(iid);
                PuppetsCreated++;
                return ps;
            }
            catch
            {
                if (go != null) { try { UnityEngine.Object.Destroy(go); } catch { } }
                return null;
            }
        }

        private static void RemovePuppet(uint id, Puppet ps, bool killedByHost)
        {
            _puppets.Remove(id);
            if (ps == null) return;
            FighterPlane fp = ps.Plane;
            if (fp == null) return;
            try
            {
                int iid = fp.GetInstanceID();
                uint mapped;
                if (_puppetByInstance.TryGetValue(iid, out mapped) && mapped == id) _puppetByInstance.Remove(iid);
            }
            catch { }
            PuppetsDestroyed++;
            if (killedByHost) ExplodePuppet(fp);
            try { if (fp != null) UnityEngine.Object.Destroy(fp.gameObject); } catch { }
        }

        /// <summary>Mirror the host's kill with the game's own explosion effect. Does NOT
        /// call FighterPlane.SetDestroyed: that would fire mission triggers, award stats
        /// and register XP on the guest for a kill the host already settled.</summary>
        private static void ExplodePuppet(FighterPlane fp)
        {
            try
            {
                if (!_explodeFieldTried)
                {
                    _explodeFieldTried = true;
                    try { _explodeField = AccessTools.Field(typeof(FighterPlane), "m_explodeEffect"); } catch { }
                }
                if (_explodeField == null || fp == null) return;
                GameObject fx = _explodeField.GetValue(fp) as GameObject;
                if (fx == null) return;
                var pool = Singleton<PoolManager>.Instance;
                if (pool == null) return;
                GameObject go = pool.GetFromPoolSlow(fx);
                if (go != null) go.btransform().SetFromCurrentPage(fp.transform.position);
            }
            catch { }
        }

        /// <summary>Every frame (CoopPlugin.LateUpdate): move puppets along the host's
        /// data and hide fighters spawned by the guest's own mission scripts.</summary>
        public static void LateTick()
        {
            try
            {
                string scene = "";
                try { scene = SceneManager.GetActiveScene().name; } catch { }
                if (scene != _scene)
                {
                    // Mission/scene changed: old puppet objects are gone with the scene.
                    ResetState(false);
                    _scene = scene;
                }

                CoopPlugin p = CoopPlugin.Local;
                bool guestOnline = p != null && p.IsOnline && !p.IsHost;
                if (!guestOnline)
                {
                    if (_mirrorActive || _puppets.Count > 0) ResetState(true);
                    return;
                }
                if (!_mirrorActive) return;

                float dt = Time.deltaTime;
                if (dt > 0f)
                {
                    float k = 1f - Mathf.Exp(-16f * dt);
                    float now = Time.time;
                    foreach (var kv in _puppets)
                    {
                        Puppet ps = kv.Value;
                        if (ps == null || ps.Plane == null) continue;
                        float age = Mathf.Clamp(now - ps.TargetTime, 0f, 0.3f);
                        Vector3 desired = ps.TargetPos + ps.Vel * age;
                        Transform tr = ps.Plane.transform;
                        tr.position = Vector3.Lerp(tr.position, desired, k);
                        tr.rotation = Quaternion.Slerp(tr.rotation, ps.TargetRot, k);
                    }
                }

                RetireLocalFighters();
            }
            catch { }
        }

        private static void RetireLocalFighters()
        {
            try
            {
                var coord = Singleton<FighterCoordinator>.Instance;
                if (coord == null) return;
                var fighters = coord.GetAllFighters();
                if (fighters == null || fighters.Count == 0) return;
                _all.Clear();
                _all.AddRange(fighters);
                for (int i = 0; i < _all.Count; i++)
                {
                    FighterPlane fp = _all[i];
                    if (fp == null) continue;
                    int iid;
                    try { iid = fp.GetInstanceID(); } catch { continue; }
                    if (_puppetByInstance.ContainsKey(iid)) continue;
                    // Spawned by this machine's own mission script (wave / out-of-bounds /
                    // endless / ace / launcher / ...): not part of the host's roster -> hide.
                    CleanupLocalAce(fp);
                    try { if (fp.gameObject.activeSelf) fp.gameObject.SetActive(false); } catch { }
                    if (_retiredIds.Add(iid)) LocalRetired++;
                }
            }
            catch { }
        }

        /// <summary>A locally spawned DLC ace that is about to be retired may already have
        /// registered its own "defeat the ace" objective (and marked itself encountered)
        /// during its first Update. The host's ace arrives as a separate puppet, so drop
        /// that local objective again and stop the component from failing it on destroy.</summary>
        private static void CleanupLocalAce(FighterPlane fp)
        {
            try
            {
                AceFighterInMission ace = fp.GetComponentInChildren<AceFighterInMission>(true);
                if (ace == null) return;
                if (!_aceFieldsTried)
                {
                    _aceFieldsTried = true;
                    try { _aceObjectiveField = AccessTools.Field(typeof(AceFighterInMission), "m_defeatObjective"); } catch { }
                    try { _aceDestroyedField = AccessTools.Field(typeof(AceFighterInMission), "m_isDestroyed"); } catch { }
                }
                if (_aceObjectiveField != null)
                {
                    var obj = _aceObjectiveField.GetValue(ace) as ObjectiveManager.Objective;
                    if (obj != null)
                    {
                        var om = Singleton<ObjectiveManager>.Instance;
                        if (om != null) om.RemoveObjective(obj);
                        _aceObjectiveField.SetValue(ace, null);
                    }
                }
                if (_aceDestroyedField != null) _aceDestroyedField.SetValue(ace, true);
            }
            catch { }
        }

        private static void ResetState(bool destroyPuppets)
        {
            if (destroyPuppets)
            {
                foreach (var kv in _puppets)
                {
                    Puppet ps = kv.Value;
                    if (ps != null && ps.Plane != null)
                    {
                        try { UnityEngine.Object.Destroy(ps.Plane.gameObject); } catch { }
                    }
                }
            }
            _puppets.Clear();
            _puppetByInstance.Clear();
            _retiredIds.Clear();
            _seen.Clear();
            _remove.Clear();
            _mirrorActive = false;
            LastRosterCount = 0;
        }

        /// <summary>Guest disconnected: drop puppets and stop mirroring. The guest's own
        /// fighters that were hidden stay hidden (they belong to an abandoned co-op run).</summary>
        public static void ResetOnDisconnect()
        {
            try { ResetState(true); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // v1.6.0: on a guest that mirrors the host's fighter roster, the guest's own
    // mission scripts must not spawn / launch / pick enemy aircraft any more.
    // Every prefix is a pass-through unless FighterSync.SuppressLocalSpawns is true
    // (new host + connected guest + roster received), so single-player and older
    // hosts keep their original behaviour.
    // ------------------------------------------------------------------

    /// <summary>Initial fighter waves placed in the mission (FightersHazardArea.Spawn).</summary>
    [HarmonyPatch(typeof(FightersHazardArea), "Spawn")]
    internal static class P_FightersHazardArea_Spawn
    {
        static bool Prefix() { try { return !FighterSync.SuppressLocalSpawns; } catch { return true; } }
    }

    /// <summary>Repeated "bomber left the mission area" fighter waves.</summary>
    [HarmonyPatch(typeof(OutOfBoundsTrigger), "Update")]
    internal static class P_OutOfBoundsTrigger_Update
    {
        static bool Prefix() { try { return !FighterSync.SuppressLocalSpawns; } catch { return true; } }
    }

    /// <summary>DLC (Secret Weapons) V1/V2 launch sites: the host launches, the guest mirrors the rocket.</summary>
    [HarmonyPatch(typeof(LauncherSite), "Update")]
    internal static class P_LauncherSite_Update
    {
        static bool Prefix() { try { return !FighterSync.SuppressLocalSpawns; } catch { return true; } }
    }

    /// <summary>DLC enemy fighter aces: the host rolls which ace appears, the guest mirrors it.</summary>
    [HarmonyPatch(typeof(AceFighterSpawner), "Init")]
    internal static class P_AceFighterSpawner_Init
    {
        static bool Prefix() { try { return !FighterSync.SuppressLocalSpawns; } catch { return true; } }
    }

    /// <summary>Triggered ace spawns (AceFighterSpawner.DoSpawn) are host-only while mirroring.</summary>
    [HarmonyPatch(typeof(AceFighterSpawner), "DoSpawn")]
    internal static class P_AceFighterSpawner_DoSpawn
    {
        static bool Prefix() { try { return !FighterSync.SuppressLocalSpawns; } catch { return true; } }
    }
}
