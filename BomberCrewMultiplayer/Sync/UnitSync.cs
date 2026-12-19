using System;
using System.Collections.Generic;
using System.Reflection;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// Sync for the aircraft itself and its weapons (v0.9).
    ///
    /// v0.8 mirrored damage dealt to mission targets, but everything happening
    /// *on* the bomber stayed local: the other player kept an intact fuselage, a
    /// full bomb bay and silent turrets while his own bombs fell and his own guns
    /// burned through ammo. Three lanes close that gap:
    ///
    ///   KIND_HULL  host -> guest. Every DamageGetPassthrough that lands on a
    ///              bomber part (fuselage section, engine, fuel, hydraulics,
    ///              oxygen, electrics, gear, crewman) is forwarded with the part's
    ///              hierarchy path, and re-applied on the peer through the same
    ///              entry point. The guest's own copies are blocked meanwhile, so
    ///              both aircraft carry exactly the host's damage, engine fires and
    ///              injuries instead of accumulating two independent sets.
    ///
    ///   KIND_BOMB  both ways. The rack states (Unarmed / Armed / Dropped) are
    ///              polled and diffed; a drop on either side clears the same racks
    ///              everywhere, which is what the ammo counter reads.
    ///
    ///   KIND_GUN   both ways. Per turret station: aim angles plus the firing flag.
    ///              Replayed on the peer with SetFireFake so it flashes, sounds and
    ///              burns ammo without dealing a second copy of the damage (the
    ///              bullets themselves are already reported by KIND_DAMAGE).
    ///
    /// A station is driven by whoever has a crewman sitting in it, so the two
    /// players can man different turrets without fighting over the same one.
    /// </summary>
    internal static class UnitSync
    {
        public const byte KIND_HULL = 45;
        public const byte KIND_BOMB = 46;
        public const byte KIND_GUN = 47;

        public static bool IsKind(byte kind)
        {
            return kind >= KIND_HULL && kind <= KIND_GUN;
        }

        // ---------------- counters (F8 panel) ----------------
        public static int HullOut, HullIn, BombIn, GunIn, Failures;

        /// <summary>Set while we apply a remote hull hit (no echo).</summary>
        public static bool ApplyingHull;

        /// <summary>Seconds since the host last sent us anything (guest fails open).</summary>
        public static float SinceHostPacket = 999f;

        private const int MaxHullPerPacket = 24;
        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private class HullHit
        {
            public string Path;
            public float Amount;
            public byte Type;
        }

        private static readonly List<HullHit> _hullQueue = new List<HullHit>();
        private static float _hullTimer;

        private static byte[] _bombCache;
        private static float _bombTimer;

        private static readonly List<StationGunner> _guns = new List<StationGunner>();
        private static readonly List<string> _gunKeys = new List<string>();
        private static readonly List<RaycastGunTurret> _turretBuf = new List<RaycastGunTurret>();
        private static readonly List<bool> _firingBuf = new List<bool>();
        private static string _gunCacheOwner = "";
        private static float _gunCacheAge = 999f;
        private static float _gunTimer;

        private static FieldInfo _fNodeY, _fNodeX, _fRaycastGuns, _fFiring;
        private static bool _gunFieldsResolved;

        private static GameObject _bomber;

        // ------------------------------------------------------------------
        // lifecycle
        // ------------------------------------------------------------------

        public static void NoteHostPacket()
        {
            SinceHostPacket = 0f;
        }

        public static void Tick(float dt)
        {
            try
            {
                SinceHostPacket += dt;

                GameObject bomber = CommandSync.Bomber();
                if (bomber != _bomber)
                {
                    _bomber = bomber;
                    _bombCache = null;
                    _gunCacheOwner = "";
                    _gunCacheAge = 999f;
                    // v1.1.6: object ids can be reused in the next mission — drop
                    // remote-ordnance markings whenever the bomber changes.
                    OrdnanceSync.Clear();
                }
                if (bomber == null) return;

                CoopPlugin p = CoopPlugin.Local;
                if (p == null || !p.IsOnline) return;

                _hullTimer += dt;
                if (_hullTimer >= 0.1f)
                {
                    _hullTimer = 0f;
                    FlushHull();
                }

                _bombTimer += dt;
                if (_bombTimer >= 0.1f)
                {
                    _bombTimer = 0f;
                    PollBombs(bomber);
                }

                _gunTimer += dt;
                if (_gunTimer >= 0.1f)
                {
                    _gunTimer = 0f;
                    PollGuns(bomber);
                }
            }
            catch (Exception e)
            {
                if (Failures++ < 5) Warn("tick: " + e.Message);
            }
        }

        public static void ResetCache()
        {
            _hullQueue.Clear();
            _bombCache = null;
            _gunCacheOwner = "";
            _gunCacheAge = 999f;
            _guns.Clear();
            _gunKeys.Clear();
            _bomber = null;
        }

        private static bool IsHost()
        {
            CoopPlugin p = CoopPlugin.Local;
            return p != null && p.IsOnline && p.IsHost;
        }

        private static CoopPlugin Plugin()
        {
            CoopPlugin p = CoopPlugin.Local;
            return p != null && p.IsOnline ? p : null;
        }

        private static void Warn(string msg)
        {
            if (CoopPlugin.Log != null) CoopPlugin.Log.LogWarning("UnitSync " + msg);
        }

        // ------------------------------------------------------------------
        // hull damage
        // ------------------------------------------------------------------

        /// <summary>
        /// Called from the DamageGetPassthrough prefix of every bomber-part type.
        ///
        /// The aircraft is a single shared object, so its damage must be global and
        /// single-sourced. The host owns the aircraft's integrity: it applies every
        /// hit locally, then broadcasts it to every guest. A guest does NOT apply a
        /// hit locally (that would double the damage), but it DOES upload the hit to
        /// the host, so an attack that only landed on the guest's copy still counts
        /// — otherwise the shared aircraft would be immortal against guest-side AI.
        ///
        /// Returns false only on the guest to swallow the local duplicate; the host
        /// side always returns true (its local hit is the authoritative one).
        /// </summary>
        public static bool OnBomberPartDamage(Damageable victim, float amount, DamageSource ds)
        {
            if (ApplyingHull) return true;
            if (victim == null || amount <= 0f) return true;

            CoopPlugin p = Plugin();
            if (p == null) return true;

            // v1.3.3 hull policy:
            //   * HOST applies every hit locally and broadcasts it (single source).
            //   * GUEST applies nothing locally (the host's broadcast arrives) and
            //     uploads ONLY hits caused by its OWN ordnance (its bombs / its
            //     rocket — since v1.1.6 the peer's replayed copies deal no damage,
            //     so the sender's blast is the only copy that exists).
            //     Enemy fire / flak / collisions / fire DoT are simulated on the
            //     host as well; uploading the guest's duplicate of those made enemy
            //     damage count roughly twice (and flooded the hull channel).
            bool ownOrdnance = OrdnanceSync.LocalBlastFrame == Time.frameCount;

            GameObject bomber = CommandSync.Bomber();
            if (bomber != null && (p.IsHost || ownOrdnance))
            {
                byte t0 = 0;
                try { if (ds != null) t0 = (byte)(int)ds.m_damageType; } catch { }

                // v1.3.2: fire damage arrives every frame for every part inside a
                // burning area (FireArea.Update -> DamageUtils, ~60 hits/s per part).
                // Queueing each one would flood the 24-per-0.1s hull batch (hits
                // start to be dropped) and spam the wire. Merge fire-type hits per
                // part inside the current batch window instead; the total applied on
                // the peer is identical.
                string path0 = null;
                try { path0 = ItemPath.Rel(bomber.transform, victim.transform); } catch { }
                bool merged = false;
                if (t0 == (byte)DamageSource.DamageType.Fire && path0 != null)
                {
                    for (int i = 0; i < _hullQueue.Count; i++)
                    {
                        HullHit q = _hullQueue[i];
                        if (q.Type == t0 && q.Path == path0)
                        {
                            q.Amount += amount;
                            merged = true;
                            break;
                        }
                    }
                }
                if (!merged && _hullQueue.Count < MaxHullPerPacket * 4)
                {
                    HullHit hit = new HullHit();
                    hit.Path = path0;
                    hit.Amount = amount;
                    hit.Type = t0;
                    _hullQueue.Add(hit);
                }
            }

            if (p.IsHost)
            {
                return true;   // host applies the hit locally
            }

            // Guest: do not apply locally — the host's broadcast will. Fail open if
            // the host stopped talking so a lone guest is not invulnerable.
            return SinceHostPacket > 3f;
        }


        private static void FlushHull()
        {
            if (_hullQueue.Count == 0) return;

            CoopPlugin plugin = Plugin();
            if (plugin == null)
            {
                _hullQueue.Clear();
                return;
            }

            var w = new PayloadWriter();
            w.Byte(KIND_HULL);
            int n = Mathf.Min(_hullQueue.Count, MaxHullPerPacket);
            w.Byte((byte)n);
            for (int i = 0; i < n; i++)
            {
                HullHit h = _hullQueue[i];
                w.Str(h.Path);
                w.Float(h.Amount);
                w.Byte(h.Type);
            }
            _hullQueue.RemoveRange(0, n);

            plugin.SendCommand(w.ToArray());
            HullOut++;
        }

        private static void ApplyHull(PayloadReader r)
        {
            GameObject bomber = CommandSync.Bomber();
            if (bomber == null) return;

            int n = r.Byte();
            bool prev = ApplyingHull;
            ApplyingHull = true;
            try
            {
                for (int i = 0; i < n; i++)
                {
                    string path = r.Str();
                    float amount = r.Float();
                    byte type = r.Byte();

                    Transform tr = ItemPath.ResolveRel(bomber.transform, path);
                    if (tr == null) continue;

                    Damageable d = tr.GetComponent<Damageable>();
                    if (d == null) d = tr.GetComponentInChildren<Damageable>();
                    if (d == null || amount <= 0f) continue;

                    var ds = new DamageSource();
                    ds.m_damageType = (DamageSource.DamageType)(int)type;
                    ds.m_position = tr.position;
                    ds.m_damageShapeEffect = DamageSource.DamageShape.None;

                    try { d.DamageGetPassthrough(amount, ds); HullIn++; }
                    catch { }
                }
            }
            finally
            {
                ApplyingHull = prev;
            }
        }

        /// <summary>
        /// Harmony cannot patch the abstract base, so every concrete bomber part
        /// that overrides DamageGetPassthrough is patched programmatically.
        /// </summary>
        public static int InstallHullPatches(Harmony harmony)
        {
            Type[] types =
            {
                typeof(BomberFuselageSection), typeof(Engine), typeof(FuelTank),
                typeof(FuelTankCombinationSystemDamage), typeof(HydraulicsTank),
                typeof(OxygenTank), typeof(ElectricalSystem), typeof(LandingGearSingle),
                typeof(CrewmanAvatar)
            };

            MethodInfo prefix = typeof(UnitSync).GetMethod("HullPrefix",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (prefix == null) return 0;

            var hm = new HarmonyMethod(prefix);
            int patched = 0;
            for (int i = 0; i < types.Length; i++)
            {
                try
                {
                    MethodInfo mi = types[i].GetMethod("DamageGetPassthrough",
                        BindingFlags.Instance | BindingFlags.Public, null,
                        new Type[] { typeof(float), typeof(DamageSource) }, null);
                    if (mi == null)
                    {
                        Warn("no DamageGetPassthrough on " + types[i].Name);
                        continue;
                    }
                    harmony.Patch(mi, hm);
                    patched++;
                }
                catch (Exception e)
                {
                    Warn("patch " + types[i].Name + " failed: " + e.Message);
                }
            }
            return patched;
        }

        // ReSharper disable once UnusedMember.Local  (invoked by Harmony)
        private static bool HullPrefix(Damageable __instance, object[] __args)
        {
            try
            {
                if (__instance == null || __args == null || __args.Length == 0) return true;

                GameObject bomber = CommandSync.Bomber();
                if (bomber == null) return true;
                if (!__instance.transform.IsChildOf(bomber.transform)) return true;

                float amount = 0f;
                try { amount = Convert.ToSingle(__args[0]); } catch { return true; }

                DamageSource ds = __args.Length > 1 ? __args[1] as DamageSource : null;
                return OnBomberPartDamage(__instance, amount, ds);
            }
            catch { return true; }
        }

        // ------------------------------------------------------------------
        // bomb racks
        // ------------------------------------------------------------------

        private static void PollBombs(GameObject bomber)
        {
            BombLoad load = null;
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems != null) load = systems.GetBombLoad();
            }
            catch { }
            if (load == null) return;

            List<BombLoad.BombRackState> states = null;
            try { states = load.GetBombRackStates(); } catch { }
            if (states == null || states.Count == 0) return;

            byte[] now = new byte[states.Count];
            bool changed = _bombCache == null || _bombCache.Length != now.Length;
            for (int i = 0; i < states.Count; i++)
            {
                now[i] = (byte)(int)states[i];
                if (!changed && _bombCache[i] != now[i]) changed = true;
            }

            if (!changed) return;
            _bombCache = now;

            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            var w = new PayloadWriter();
            w.Byte(KIND_BOMB);
            w.Byte((byte)Mathf.Min(now.Length, 60));
            for (int i = 0; i < now.Length && i < 60; i++) w.Byte(now[i]);
            plugin.SendCommand(w.ToArray());
        }

        private static void ApplyBombs(PayloadReader r)
        {
            int n = r.Byte();
            List<BombLoad.BombRackState> states = null;
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                var load = systems != null ? systems.GetBombLoad() : null;
                if (load != null) states = load.GetBombRackStates();
            }
            catch { }
            if (states == null) return;

            int count = Mathf.Min(n, states.Count);
            byte[] applied = new byte[n];
            for (int i = 0; i < n; i++) applied[i] = r.Byte();

            for (int i = 0; i < count; i++)
            {
                int v = applied[i];
                if (v > 2) v = 2;
                try { states[i] = (BombLoad.BombRackState)v; BombIn++; }
                catch { }
            }

            // Remember what we just applied so the poll does not bounce it back.
            if (_bombCache == null || _bombCache.Length != count)
            {
                _bombCache = new byte[count];
                for (int i = 0; i < count; i++) _bombCache[i] = applied[i];
            }
            else
            {
                for (int i = 0; i < count; i++) _bombCache[i] = applied[i];
            }
        }

        // ------------------------------------------------------------------
        // turret stations
        // ------------------------------------------------------------------

        private static void RebuildGuns(GameObject bomber, bool force)
        {
            string owner = bomber.GetInstanceID().ToString();
            if (!force && owner == _gunCacheOwner && _gunCacheAge < 2f) return;

            _gunCacheOwner = owner;
            _gunCacheAge = 0f;
            _guns.Clear();
            _gunKeys.Clear();

            StationGunner[] found = null;
            try { found = bomber.GetComponentsInChildren<StationGunner>(true); } catch { }
            if (found == null)
            {
                // Some builds keep stations outside the systems object: fall back
                // to a scene-wide search and filter by hierarchy.
                StationGunner[] all = null;
                try { all = UnityEngine.Object.FindObjectsOfType<StationGunner>(); } catch { }
                if (all != null)
                {
                    List<StationGunner> keep = new List<StationGunner>();
                    for (int i = 0; i < all.Length; i++)
                        if (all[i] != null && all[i].transform.IsChildOf(bomber.transform)) keep.Add(all[i]);
                    found = keep.ToArray();
                }
            }
            if (found == null) return;

            List<string> keys = new List<string>();
            for (int i = 0; i < found.Length; i++)
            {
                if (found[i] == null) continue;
                _guns.Add(found[i]);
                keys.Add(ItemPath.Rel(bomber.transform, found[i].transform));
            }
            keys.Sort(string.CompareOrdinal);

            // reorder _guns to match the sorted key order
            List<StationGunner> ordered = new List<StationGunner>();
            for (int k = 0; k < keys.Count; k++)
            {
                for (int i = 0; i < _guns.Count; i++)
                {
                    if (_guns[i] == null) continue;
                    if (ItemPath.Rel(bomber.transform, _guns[i].transform) == keys[k])
                    {
                        ordered.Add(_guns[i]);
                        break;
                    }
                }
            }
            _guns.Clear();
            _guns.AddRange(ordered);
            _gunKeys.Clear();
            _gunKeys.AddRange(keys);
        }

        private static void ResolveGunFields()
        {
            if (_gunFieldsResolved) return;
            _gunFieldsResolved = true;
            try { _fNodeY = AccessTools.Field(typeof(StationGunner), "m_rotationNodeY"); } catch { }
            try { _fNodeX = AccessTools.Field(typeof(StationGunner), "m_rotationNodeX"); } catch { }
            try { _fRaycastGuns = AccessTools.Field(typeof(StationGunner), "m_raycastGuns"); } catch { }
            try { _fFiring = AccessTools.Field(typeof(RaycastGunTurret), "m_firing"); } catch { }
        }

        private static bool AnyFiring(StationGunner gun)
        {
            if (_fRaycastGuns == null || _fFiring == null || gun == null) return false;
            try
            {
                var arr = _fRaycastGuns.GetValue(gun) as RaycastGunTurret[];
                if (arr == null) return false;
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i] == null) continue;
                    object v = _fFiring.GetValue(arr[i]);
                    if (v is bool && (bool)v) return true;
                }
            }
            catch { }
            return false;
        }

        private static void PollGuns(GameObject bomber)
        {
            ResolveGunFields();
            _gunCacheAge += 0.1f;
            RebuildGuns(bomber, false);
            if (_guns.Count == 0) return;

            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            var w = new PayloadWriter();
            w.Byte(KIND_GUN);
            w.Byte((byte)_guns.Count);

            for (int i = 0; i < _guns.Count; i++)
            {
                StationGunner gun = _guns[i];
                float ay = 0f, ax = 0f;
                bool firing = false;

                if (gun != null)
                {
                    firing = AnyFiring(gun);
                    try
                    {
                        Transform ny = _fNodeY != null ? _fNodeY.GetValue(gun) as Transform : null;
                        Transform nx = _fNodeX != null ? _fNodeX.GetValue(gun) as Transform : null;
                        if (ny != null) ay = ny.localRotation.eulerAngles.x;
                        if (nx != null) ax = nx.localRotation.eulerAngles.y;
                    }
                    catch { }
                }

                w.Byte((byte)i);
                w.Float(ay);
                w.Float(ax);
                w.Byte(firing ? (byte)1 : (byte)0);
            }

            plugin.SendCommand(w.ToArray());
        }

        private static void ApplyGuns(PayloadReader r)
        {
            GameObject bomber = CommandSync.Bomber();
            if (bomber == null) return;

            ResolveGunFields();
            RebuildGuns(bomber, false);

            int n = r.Byte();
            for (int i = 0; i < n; i++)
            {
                byte idx = r.Byte();
                float ay = r.Float();
                float ax = r.Float();
                bool firing = r.Byte() != 0;

                if (idx >= _guns.Count) continue;
                StationGunner gun = _guns[idx];
                if (gun == null) continue;

                // Whoever has a crewman in the seat owns this turret: do not fight
                // the local player's own aim, and make sure his shots are real.
                bool manned = false;
                try { manned = gun.HasCrewman(); } catch { }
                if (manned)
                {
                    SetFireFake(gun, false);
                    continue;
                }

                try
                {
                    Transform ny = _fNodeY != null ? _fNodeY.GetValue(gun) as Transform : null;
                    Transform nx = _fNodeX != null ? _fNodeX.GetValue(gun) as Transform : null;
                    if (ny != null) ny.localRotation = Quaternion.Euler(ay, 0f, 0f);
                    if (nx != null) nx.localRotation = Quaternion.Euler(0f, ax, 0f);
                }
                catch { }

                SetFireFake(gun, true);
                SetFiring(gun, firing);
                if (firing) GunIn++;
            }
        }

        private static void SetFireFake(StationGunner gun, bool fake)
        {
            if (_fRaycastGuns == null || gun == null) return;
            try
            {
                var arr = _fRaycastGuns.GetValue(gun) as RaycastGunTurret[];
                if (arr == null) return;
                for (int i = 0; i < arr.Length; i++)
                    if (arr[i] != null) arr[i].SetFireFake(fake);
            }
            catch { }
        }

        private static void SetFiring(StationGunner gun, bool firing)
        {
            if (_fRaycastGuns == null || gun == null) return;
            try
            {
                var arr = _fRaycastGuns.GetValue(gun) as RaycastGunTurret[];
                if (arr == null) return;
                for (int i = 0; i < arr.Length; i++)
                    if (arr[i] != null) arr[i].SetFiring(firing, Vector3.zero);
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // inbound
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;

            var r = new PayloadReader(payload);
            byte kind = r.Byte();

            bool prevApplying = ActionSync.Applying;
            ActionSync.Applying = true;
            try
            {
                switch (kind)
                {
                    case KIND_HULL: ApplyHull(r); break;
                    case KIND_BOMB: ApplyBombs(r); break;
                    case KIND_GUN: ApplyGuns(r); break;
                }
            }
            catch (Exception e)
            {
                if (Failures++ < 10) Warn("apply " + kind + ": " + e.Message);
            }
            finally
            {
                ActionSync.Applying = prevApplying;
            }
        }
    }
}
