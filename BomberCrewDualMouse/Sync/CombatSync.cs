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
    /// Combat + mission-objective sync (v0.8).
    ///
    /// Both instances run their own copy of the battle, so a bomb that fell on one
    /// side only damaged that side: the other player kept staring at a healthy
    /// factory (mission never advanced), at full-health fighters, and at a course
    /// marker nobody else had confirmed. Clicks and station orders were already
    /// replicated - what was missing was the *result* of the fighting.
    ///
    /// Five lanes fix that:
    ///
    ///   KIND_DAMAGE  both peers report the damage they actually dealt, batched at
    ///                10 Hz and applied on the peer through the game's own damage
    ///                entry point (Damageable.DamageGetPassthrough), so kill /
    ///                objective / mission-log logic runs there too.
    ///   KIND_WORLD   the host's authoritative health/tag snapshot at 4 Hz. It
    ///                pulls the guest's numbers back in line, which heals any drift
    ///                (lost packet, different bullet roll) with no rollback.
    ///   KIND_TAG     radar / bomb-target tagging. "I locked it" used to be local
    ///                only; now the peer locks the same object, which makes its
    ///                navigator plot the same course (MissionTarget.OnTagComplete).
    ///   KIND_NAV     a confirmed course point. The aircraft pose synced, but the
    ///                destination did not, so the two pilots flew to two places.
    ///   KIND_OBJ     objective completion state, so the checklist matches.
    ///
    /// Objects are identified by hierarchy-path hash (see ItemPath): both clients
    /// load the same mission prefab, so the paths match. Missing ids are skipped,
    /// never guessed by position - targets sit too close together for that.
    /// </summary>
    internal static class CombatSync
    {
        // ---------------- wire kinds (40+ is a free range) ----------------
        public const byte KIND_DAMAGE = 40;
        public const byte KIND_WORLD = 41;
        public const byte KIND_TAG = 42;
        public const byte KIND_NAV = 43;
        public const byte KIND_OBJ = 44;

        public static bool IsKind(byte kind)
        {
            return kind >= KIND_DAMAGE && kind <= KIND_OBJ;
        }

        // ---------------- counters (F8 panel) ----------------
        public static int DmgOut, DmgIn, WorldIn, TagOut, TagIn, NavOut, NavIn, ObjIn, Failures;

        private const byte FLAG_DESTROYED = 1;
        private const byte FLAG_TAGGED = 2;
        private const int MaxBatch = 64;
        private const int MaxTargets = 96;

        /// <summary>True while a remote packet is being applied (no echo).</summary>
        private static bool _suppress;

        private static float _cacheAge = 999f;
        private static string _cacheScene = "";
        private static float _dmgTimer;
        private static float _worldTimer;

        private static readonly List<Damageable> _targetList = new List<Damageable>();
        private static readonly Dictionary<uint, Damageable> _targetById = new Dictionary<uint, Damageable>();
        private static readonly Dictionary<Damageable, uint> _idByTarget = new Dictionary<Damageable, uint>();
        private static readonly List<FighterPlane> _fighterList = new List<FighterPlane>();
        private static readonly Dictionary<ushort, FighterPlane> _fighterByKey = new Dictionary<ushort, FighterPlane>();

        private static readonly Dictionary<uint, float> _dmgTargets = new Dictionary<uint, float>();
        private static readonly Dictionary<ushort, float> _dmgFighters = new Dictionary<ushort, float>();

        private static readonly Dictionary<Type, FieldInfo> _tagFields = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> _startHpFields = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> _destroyedFields = new Dictionary<Type, FieldInfo>();
        private static FieldInfo _navPointField;
        private static bool _navFieldResolved;

        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // ------------------------------------------------------------------
        // lifecycle
        // ------------------------------------------------------------------

        public static void Tick(float dt)
        {
            try
            {
                _cacheAge += dt;
                RefreshCache(false);

                _dmgTimer += dt;
                if (_dmgTimer >= 0.1f)
                {
                    _dmgTimer = 0f;
                    FlushDamage();
                }

                if (IsHost())
                {
                    _worldTimer += dt;
                    if (_worldTimer >= 0.25f)
                    {
                        _worldTimer = 0f;
                        SendWorld();
                    }
                }
            }
            catch (Exception e)
            {
                if (Failures++ < 5) Warn("tick: " + e.Message);
            }
        }

        /// <summary>Mission change: forget every cached binding.</summary>
        public static void ResetCache()
        {
            _cacheAge = 999f;
            _cacheScene = "";
            _targetList.Clear();
            _targetById.Clear();
            _idByTarget.Clear();
            _fighterList.Clear();
            _fighterByKey.Clear();
            _dmgTargets.Clear();
            _dmgFighters.Clear();
            UnitSync.ResetCache();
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
            if (CoopPlugin.Log != null) CoopPlugin.Log.LogWarning("CombatSync " + msg);
        }

        // ------------------------------------------------------------------
        // reflection helpers (cached per type)
        // ------------------------------------------------------------------

        private static FieldInfo FieldOf(Dictionary<Type, FieldInfo> cache, Type t, string name)
        {
            FieldInfo f;
            if (cache.TryGetValue(t, out f)) return f;
            try { f = t.GetField(name, AnyInstance); } catch { f = null; }
            cache[t] = f;
            return f;
        }

        private static TaggableItem TagOf(Damageable d)
        {
            if (d == null) return null;
            try
            {
                FieldInfo f = FieldOf(_tagFields, d.GetType(), "m_taggableItem");
                return f != null ? f.GetValue(d) as TaggableItem : null;
            }
            catch { return null; }
        }

        private static float StartHpOf(Damageable d)
        {
            if (d == null) return 1f;
            try
            {
                FieldInfo f = FieldOf(_startHpFields, d.GetType(), "m_startHP");
                if (f != null)
                {
                    object v = f.GetValue(d);
                    if (v is float && (float)v > 0f) return (float)v;
                }
            }
            catch { }
            return 1f;
        }

        private static bool IsDestroyedFlag(Damageable d)
        {
            if (d == null) return false;
            try
            {
                FieldInfo f = FieldOf(_destroyedFields, d.GetType(), "m_destroyed");
                if (f != null)
                {
                    object v = f.GetValue(d);
                    if (v is bool) return (bool)v;
                }
            }
            catch { }
            try
            {
                var smooth = d as SmoothDamageable;
                return smooth != null && smooth.GetHealthNormalised() <= 0.001f;
            }
            catch { return false; }
        }

        private static float NormOf(Damageable d)
        {
            try
            {
                var smooth = d as SmoothDamageable;
                if (smooth != null) return Mathf.Clamp01(smooth.GetHealthNormalised());
            }
            catch { }
            return 1f;
        }

        // ------------------------------------------------------------------
        // registry: which objects exist on this side
        // ------------------------------------------------------------------

        private static void RefreshCache(bool force)
        {
            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }

            bool stale = force || scene != _cacheScene || _cacheAge >= 2f;
            if (!stale) return;

            // Only bother inside a mission (the airbase has no fighters/targets).
            if (!force && CommandSync.Bomber() == null)
            {
                _cacheAge = 1.5f;
                return;
            }

            _cacheScene = scene;
            _cacheAge = 0f;
            _targetList.Clear();
            _targetById.Clear();
            _idByTarget.Clear();
            _fighterList.Clear();
            _fighterByKey.Clear();

            try
            {
                MissionTarget[] plain = UnityEngine.Object.FindObjectsOfType<MissionTarget>();
                if (plain != null)
                    for (int i = 0; i < plain.Length; i++) AddTarget(plain[i]);
            }
            catch { }

            try
            {
                MissionTargetDam[] dams = UnityEngine.Object.FindObjectsOfType<MissionTargetDam>();
                if (dams != null)
                    for (int i = 0; i < dams.Length; i++) AddTarget(dams[i]);
            }
            catch { }

            try
            {
                var coord = Singleton<FighterCoordinator>.Instance;
                var fighters = coord != null ? coord.GetAllFighters() : null;
                if (fighters != null)
                {
                    for (int i = 0; i < fighters.Count && _fighterList.Count < MaxBatch; i++)
                    {
                        FighterPlane fp = fighters[i];
                        if (fp == null) continue;
                        _fighterList.Add(fp);
                        ushort key = StateSync.FighterKey(fp);
                        if (key != 0xFFFF && !_fighterByKey.ContainsKey(key)) _fighterByKey[key] = fp;
                    }
                }
            }
            catch { }
        }

        private static void AddTarget(Damageable d)
        {
            if (d == null || _targetList.Count >= MaxTargets) return;
            if (_idByTarget.ContainsKey(d)) return;

            _targetList.Add(d);
            uint id = HashPath(ItemPath.Of(d.transform));
            if (id == 0) id = 1;
            _idByTarget[d] = id;
            if (!_targetById.ContainsKey(id)) _targetById[id] = d;
        }

        private static uint IdOf(Damageable d)
        {
            uint id;
            if (_idByTarget.TryGetValue(d, out id)) return id;

            id = HashPath(ItemPath.Of(d.transform));
            if (id == 0) id = 1;

            _idByTarget[d] = id;
            if (!_targetById.ContainsKey(id)) _targetById[id] = d;
            return id;
        }

        /// <summary>FNV-1a over the hierarchy path. Same mission = same id on both sides.</summary>
        private static uint HashPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            uint h = 2166136261u;
            for (int i = 0; i < path.Length; i++)
            {
                h ^= path[i];
                h *= 16777619u;
            }
            return h;
        }

        private static Damageable ResolveTarget(uint id)
        {
            Damageable d;
            if (_targetById.TryGetValue(id, out d) && d != null) return d;
            RefreshCache(true);
            if (_targetById.TryGetValue(id, out d) && d != null) return d;
            return null;
        }

        private static FighterPlane ResolveFighter(ushort key)
        {
            FighterPlane fp;
            if (_fighterByKey.TryGetValue(key, out fp) && fp != null) return fp;
            RefreshCache(true);
            if (_fighterByKey.TryGetValue(key, out fp) && fp != null) return fp;
            return null;
        }

        private static BomberNavigation GetNav()
        {
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                return systems != null ? systems.GetBomberNavigation() : null;
            }
            catch { return null; }
        }

        // ------------------------------------------------------------------
        // capture (local game dealt damage / locked a target / set a course)
        // ------------------------------------------------------------------

        public static void CaptureTargetDamage(Damageable target, float amount)
        {
            if (_suppress || ActionSync.Applying || target == null || amount <= 0f) return;
            if (Plugin() == null) return;

            uint id = IdOf(target);
            float sum;
            _dmgTargets.TryGetValue(id, out sum);
            _dmgTargets[id] = sum + amount;
        }

        public static void CaptureFighterDamage(FighterPlane fp, float amount)
        {
            if (_suppress || ActionSync.Applying || fp == null || amount <= 0f) return;
            if (Plugin() == null) return;

            ushort key = StateSync.FighterKey(fp);
            if (key == 0xFFFF) return;              // not registered yet; the snapshot covers it

            float sum;
            _dmgFighters.TryGetValue(key, out sum);
            _dmgFighters[key] = sum + amount;
        }

        public static void CaptureTag(TaggableItem item, bool complete)
        {
            if (_suppress || ActionSync.Applying || item == null) return;
            if (item.IsFullyTagged() == complete) return;      // nothing changed

            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            // v0.9: identify the taggable item itself instead of its MissionTarget
            // parent. Radar also locks fighters, navigation points, photo sites and
            // the airbase - none of which hang off a MissionTarget, so the old
            // owner lookup dropped every one of those locks on the floor.
            var w = new PayloadWriter();
            w.Byte(KIND_TAG);
            w.Byte(complete ? (byte)1 : (byte)0);

            FighterPlane fp = null;
            try { fp = item.GetComponentInParent<FighterPlane>(); } catch { }

            if (fp != null)
            {
                // Fighters are spawned at runtime: their hierarchy path is not
                // comparable, the wing/index key is.
                ushort key = StateSync.FighterKey(fp);
                if (key == 0xFFFF) return;
                w.Byte(1);
                w.UShort(key);
            }
            else
            {
                w.Byte(0);
                w.Str(ItemPath.Of(item.transform));
            }

            plugin.SendCommand(w.ToArray());
            TagOut++;
        }

        /// <summary>Serialise a whole navigation point (flags + optional chain).</summary>
        private static void WriteNavPoint(PayloadWriter w, BomberNavigation.NavigationPoint p, int depth)
        {
            byte flags = 0;
            if (p.m_hasDirection) flags |= 1;
            if (p.m_switchToLandingState) flags |= 2;
            if (p.m_goToNextPreLanding) flags |= 4;
            if (p.m_isUserPlaced) flags |= 8;
            if (p.m_holdSteady) flags |= 16;
            if (p.m_forceNormalLowAltitude) flags |= 32;
            if (p.m_forceUltraLowAltitude) flags |= 64;
            if (p.m_next != null && depth < 3) flags |= 128;

            w.Byte(flags);
            w.Double(p.m_position.x); w.Double(p.m_position.y); w.Double(p.m_position.z);
            w.Byte((byte)p.m_navPointType);
            w.Float(p.m_direction.x); w.Float(p.m_direction.y); w.Float(p.m_direction.z);
            w.Int(p.m_nextPreLanding);
            w.Str(p.m_associatedObject != null ? ItemPath.Of(p.m_associatedObject.transform) : "");

            if ((flags & 128) != 0) WriteNavPoint(w, p.m_next, depth + 1);
        }

        private static BomberNavigation.NavigationPoint ReadNavPoint(PayloadReader r, int depth)
        {
            byte flags = r.Byte();
            var p = new BomberNavigation.NavigationPoint();
            p.m_position = new Vector3d(r.Double(), r.Double(), r.Double());
            p.m_navPointType = (BomberNavigation.NavigationPointType)r.Byte();
            p.m_direction = new Vector3(r.Float(), r.Float(), r.Float());
            p.m_nextPreLanding = r.Int();

            p.m_hasDirection = (flags & 1) != 0;
            p.m_switchToLandingState = (flags & 2) != 0;
            p.m_goToNextPreLanding = (flags & 4) != 0;
            p.m_isUserPlaced = (flags & 8) != 0;
            p.m_holdSteady = (flags & 16) != 0;
            p.m_forceNormalLowAltitude = (flags & 32) != 0;
            p.m_forceUltraLowAltitude = (flags & 64) != 0;

            string assocPath = r.Str();
            if (!string.IsNullOrEmpty(assocPath))
            {
                Transform tr = ItemPath.Resolve(assocPath);
                if (tr != null) p.m_associatedObject = tr.gameObject;
            }

            if ((flags & 128) != 0 && depth < 3) p.m_next = ReadNavPoint(r, depth + 1);
            return p;
        }

        /// <summary>A confirmed course point (navigator / tagged target).</summary>
        public static void CaptureNavPoint(BomberNavigation.NavigationPoint p)
        {
            if (_suppress || ActionSync.Applying || p == null) return;
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            var w = new PayloadWriter();
            w.Byte(KIND_NAV);
            WriteNavPoint(w, p, 0);
            plugin.SendCommand(w.ToArray());
            NavOut++;
        }

        // ------------------------------------------------------------------
        // outbound: batched damage (both sides) + world snapshot (host)
        // ------------------------------------------------------------------

        private static void FlushDamage()
        {
            if (_dmgTargets.Count == 0 && _dmgFighters.Count == 0) return;

            CoopPlugin plugin = Plugin();
            if (plugin == null)
            {
                _dmgTargets.Clear();
                _dmgFighters.Clear();
                return;
            }

            var w = new PayloadWriter();
            w.Byte(KIND_DAMAGE);

            List<uint> targetKeys = new List<uint>(_dmgTargets.Keys);
            int nT = Mathf.Min(targetKeys.Count, MaxBatch);
            w.Byte((byte)nT);
            for (int i = 0; i < nT; i++)
            {
                uint key = targetKeys[i];
                w.UInt(key);
                w.Float(_dmgTargets[key]);
                _dmgTargets.Remove(key);
            }

            List<ushort> fighterKeys = new List<ushort>(_dmgFighters.Keys);
            int nF = Mathf.Min(fighterKeys.Count, MaxBatch);
            w.Byte((byte)nF);
            for (int i = 0; i < nF; i++)
            {
                ushort key = fighterKeys[i];
                w.UShort(key);
                w.Float(_dmgFighters[key]);
                _dmgFighters.Remove(key);
            }

            plugin.SendCommand(w.ToArray());
            DmgOut++;
        }

        private static void SendWorld()
        {
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;
            if (_targetList.Count == 0 && _fighterList.Count == 0) return;

            var w = new PayloadWriter();
            w.Byte(KIND_WORLD);

            int nT = Mathf.Min(_targetList.Count, MaxTargets);
            w.Byte((byte)nT);
            for (int i = 0; i < nT; i++)
            {
                Damageable d = _targetList[i];
                if (d == null) { w.UInt(0); w.Byte(255); w.Byte(0); continue; }

                float norm = NormOf(d);
                bool tagged = false;
                try
                {
                    TaggableItem tag = TagOf(d);
                    if (tag != null) tagged = tag.IsFullyTagged();
                }
                catch { }

                byte flags = 0;
                if (IsDestroyedFlag(d)) flags |= FLAG_DESTROYED;
                if (tagged) flags |= FLAG_TAGGED;

                w.UInt(IdOf(d));
                w.Byte((byte)Mathf.Clamp(Mathf.RoundToInt(norm * 255f), 0, 255));
                w.Byte(flags);
            }

            int nF = Mathf.Min(_fighterList.Count, MaxBatch);
            w.Byte((byte)nF);
            for (int i = 0; i < nF; i++)
            {
                FighterPlane fp = _fighterList[i];
                if (fp == null) { w.UShort(0xFFFF); w.Byte(255); w.Byte(0); continue; }

                ushort key = StateSync.FighterKey(fp);
                float norm = 1f;
                bool dead = false;
                try { norm = Mathf.Clamp01(fp.GetHealthNormalised()); } catch { }
                try { dead = fp.IsDestroyed(); } catch { }

                w.UShort(key);
                w.Byte((byte)Mathf.Clamp(Mathf.RoundToInt(norm * 255f), 0, 255));
                w.Byte(dead ? FLAG_DESTROYED : (byte)0);
            }

            plugin.SendCommand(w.ToArray());
        }

        // ------------------------------------------------------------------
        // inbound
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;

            PayloadReader r = new PayloadReader(payload);
            byte kind = r.Byte();

            bool prevApplying = ActionSync.Applying;
            _suppress = true;
            ActionSync.Applying = true;
            try
            {
                switch (kind)
                {
                    case KIND_DAMAGE: ApplyDamage(r); break;
                    case KIND_WORLD: ApplyWorld(r); break;
                    case KIND_TAG: ApplyTag(r); break;
                    case KIND_NAV: ApplyNav(r); break;
                    case KIND_OBJ: ApplyObjectives(r); break;
                }
            }
            catch (Exception e)
            {
                if (Failures++ < 10) Warn("apply: " + e.Message);
            }
            finally
            {
                _suppress = false;
                ActionSync.Applying = prevApplying;
            }
        }

        private static void ApplyDamage(PayloadReader r)
        {
            RefreshCache(false);

            int nT = r.Byte();
            for (int i = 0; i < nT; i++)
            {
                uint id = r.UInt();
                float amount = r.Float();
                Damageable d = ResolveTarget(id);
                if (d == null || amount <= 0f) continue;

                try { d.DamageGetPassthrough(amount, null); DmgIn++; }
                catch { }
            }

            int nF = r.Byte();
            for (int i = 0; i < nF; i++)
            {
                ushort key = r.UShort();
                float amount = r.Float();
                FighterPlane fp = ResolveFighter(key);
                if (fp == null || amount <= 0f) continue;

                try { fp.Damage(amount, null); DmgIn++; }
                catch { }
            }
        }

        private static void ApplyWorld(PayloadReader r)
        {
            RefreshCache(false);

            int nT = r.Byte();
            for (int i = 0; i < nT; i++)
            {
                uint id = r.UInt();
                byte hp = r.Byte();
                byte flags = r.Byte();

                if (id == 0 || hp == 255) continue;
                Damageable d = ResolveTarget(id);
                if (d == null) continue;

                try
                {
                    bool hostDestroyed = (flags & FLAG_DESTROYED) != 0;
                    bool hostTagged = (flags & FLAG_TAGGED) != 0;
                    float hostNorm = hp / 255f;

                    float localNorm = NormOf(d);
                    float total = StartHpOf(d);

                    if (hostDestroyed)
                    {
                        if (!IsDestroyedFlag(d) && localNorm > 0.001f)
                        {
                            // Force the game's own destruction path: model swap,
                            // objective completion, mission log, trigger firing.
                            d.DamageGetPassthrough(localNorm * total + 1f, null);
                            WorldIn++;
                        }
                    }
                    else if (localNorm - hostNorm > 0.03f)
                    {
                        // Host is ahead of us: pull ourselves down. Never heal -
                        // damage is monotonic in this game.
                        d.DamageGetPassthrough((localNorm - hostNorm) * total, null);
                        WorldIn++;
                    }

                    TaggableItem tag = TagOf(d);
                    if (tag != null)
                    {
                        bool localTagged = tag.IsFullyTagged();
                        if (hostTagged && !localTagged) tag.SetTagComplete();
                        else if (!hostTagged && localTagged) tag.SetTagIncomplete();
                    }
                }
                catch { }
            }

            int nF = r.Byte();
            for (int i = 0; i < nF; i++)
            {
                ushort key = r.UShort();
                byte hp = r.Byte();
                byte flags = r.Byte();

                if (key == 0xFFFF || hp == 255) continue;
                FighterPlane fp = ResolveFighter(key);
                if (fp == null) continue;

                try
                {
                    if ((flags & FLAG_DESTROYED) != 0)
                    {
                        if (!fp.IsDestroyed()) fp.SetDestroyed(true, false, false);
                        continue;
                    }

                    float hostNorm = hp / 255f;
                    float localNorm = 1f;
                    try { localNorm = Mathf.Clamp01(fp.GetHealthNormalised()); } catch { }

                    if (localNorm - hostNorm > 0.05f)
                    {
                        float start = 100f;
                        FieldInfo f = FieldOf(_startHpFields, typeof(FighterPlane), "m_scaledStartHealth");
                        if (f != null)
                        {
                            object v = f.GetValue(fp);
                            if (v is float && (float)v > 0f) start = (float)v;
                        }
                        fp.Damage((localNorm - hostNorm) * start, null);
                        WorldIn++;
                    }
                }
                catch { }
            }
        }

        private static void ApplyTag(PayloadReader r)
        {
            bool tagged = r.Byte() != 0;
            byte scope = r.Byte();

            TaggableItem tag = null;

            if (scope == 1)
            {
                ushort key = r.UShort();
                FighterPlane fp = ResolveFighter(key);
                if (fp != null) tag = fp.GetComponentInChildren<TaggableItem>();
            }
            else
            {
                string path = r.Str();
                Transform tr = ItemPath.Resolve(path);
                if (tr != null)
                {
                    tag = tr.GetComponent<TaggableItem>();
                    if (tag == null) tag = tr.GetComponentInChildren<TaggableItem>();
                    if (tag == null) tag = tr.GetComponentInParent<TaggableItem>();
                }
            }

            if (tag == null) return;

            try
            {
                if (tagged && !tag.IsFullyTagged()) { tag.SetTagComplete(); TagIn++; }
                else if (!tagged && tag.IsFullyTagged()) { tag.SetTagIncomplete(); TagIn++; }
            }
            catch { }
        }

        private static void ApplyNav(PayloadReader r)
        {
            BomberNavigation.NavigationPoint point = ReadNavPoint(r, 0);
            if (point == null) return;

            BomberNavigation nav = GetNav();
            if (nav == null) return;

            try
            {
                // The 1-arg overload assigns the object as-is, which keeps the
                // landing chain, hold-steady and altitude flags intact. Rebuilding
                // the point through the 3-arg overload used to lose all of them,
                // so the two aircraft followed subtly different courses.
                nav.SetNavigationPoint(point);
                NavIn++;
            }
            catch { }
        }

        private static void ApplyObjectives(PayloadReader r)
        {
            int n = r.Byte();
            var manager = Singleton<ObjectiveManager>.Instance;
            if (manager == null) return;

            List<ObjectiveManager.Objective> list = null;
            try { list = manager.GetCurrentObjectives(); } catch { }
            if (list == null) return;

            for (int i = 0; i < n; i++)
            {
                uint id = r.UInt();
                byte flags = r.Byte();

                bool complete = (flags & 1) != 0;
                bool failed = (flags & 2) != 0;

                ObjectiveManager.Objective hit = null;
                for (int k = 0; k < list.Count; k++)
                {
                    ObjectiveManager.Objective o = list[k];
                    if (o == null) continue;
                    if (ObjectiveId(o) == id) { hit = o; break; }
                }
                if (hit == null) continue;

                try
                {
                    if (failed && !hit.m_failed) { manager.FailObjective(hit); ObjIn++; }
                    else if (complete && !hit.m_complete)
                    {
                        // CompleteObjective bumps one count per call; loop for
                        // multi-count objectives, bounded in case of a mismatch.
                        for (int guard = 0; guard < 16 && !hit.m_complete && !hit.m_failed; guard++)
                            manager.CompleteObjective(hit);
                        ObjIn++;
                    }
                }
                catch { }
            }
        }

        private static uint ObjectiveId(ObjectiveManager.Objective o)
        {
            string key = (o.m_objectiveTitle ?? "") + "|" + (o.m_objectiveGroup ?? "");
            return HashPath(key);
        }

        /// <summary>Host: publish objective completion so both checklists match.</summary>
        public static void SendObjectives()
        {
            if (!IsHost()) return;
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            var manager = Singleton<ObjectiveManager>.Instance;
            if (manager == null) return;

            List<ObjectiveManager.Objective> list = null;
            try { list = manager.GetCurrentObjectives(); } catch { }
            if (list == null || list.Count == 0) return;

            var w = new PayloadWriter();
            w.Byte(KIND_OBJ);
            int n = Mathf.Min(list.Count, MaxBatch);
            w.Byte((byte)n);
            for (int i = 0; i < n; i++)
            {
                ObjectiveManager.Objective o = list[i];
                byte flags = 0;
                if (o != null && o.m_complete) flags |= 1;
                if (o != null && o.m_failed) flags |= 2;
                w.UInt(o != null ? ObjectiveId(o) : 0);
                w.Byte(flags);
            }

            plugin.SendCommand(w.ToArray());
        }
    }

    // ------------------------------------------------------------------
    // capture patches
    // ------------------------------------------------------------------

    /// <summary>
    /// Damage that actually reaches a mission target. Patched on both concrete
    /// classes: factories/ships/submarines are MissionTarget, dams are
    /// MissionTargetDam, and both are hit through Damageable.DamageGetPassthrough.
    /// </summary>
    [HarmonyPatch(typeof(MissionTarget), "DamageGetPassthrough")]
    internal static class P_MissionTargetDamage
    {
        static void Prefix(MissionTarget __instance, float amt)
        {
            try { CombatSync.CaptureTargetDamage(__instance, amt); } catch { }
        }
    }

    [HarmonyPatch(typeof(MissionTargetDam), "DamageGetPassthrough")]
    internal static class P_MissionTargetDamDamage
    {
        static void Prefix(MissionTargetDam __instance, float amt)
        {
            try { CombatSync.CaptureTargetDamage(__instance, amt); } catch { }
        }
    }

    [HarmonyPatch(typeof(FighterPlane), "Damage")]
    internal static class P_FighterDamage
    {
        static void Prefix(FighterPlane __instance, float amt)
        {
            try { CombatSync.CaptureFighterDamage(__instance, amt); } catch { }
        }
    }

    /// <summary>
    /// "Lock" on the bomb target / radar. These run every frame from
    /// NavigationPoint.Update and MissionTarget.Update, so the capture only
    /// forwards a genuine state change.
    /// </summary>
    [HarmonyPatch(typeof(TaggableItem), "SetTagComplete")]
    internal static class P_TagComplete
    {
        static void Prefix(TaggableItem __instance)
        {
            try { CombatSync.CaptureTag(__instance, true); } catch { }
        }
    }

    [HarmonyPatch(typeof(TaggableItem), "SetTagIncomplete")]
    internal static class P_TagIncomplete
    {
        static void Prefix(TaggableItem __instance)
        {
            try { CombatSync.CaptureTag(__instance, false); } catch { }
        }
    }

    /// <summary>A course was confirmed: both pilots must fly to the same point.</summary>
    [HarmonyPatch(typeof(BomberNavigation), "SetNavigationPoint", new Type[] { typeof(BomberNavigation.NavigationPoint) })]
    internal static class P_NavPointSet
    {
        static void Prefix(BomberNavigation.NavigationPoint targetPoint)
        {
            try { CombatSync.CaptureNavPoint(targetPoint); } catch { }
        }
    }

    [HarmonyPatch(typeof(BomberNavigation), "SetNavigationPoint",
        new Type[] { typeof(Vector3d), typeof(BomberNavigation.NavigationPointType), typeof(GameObject) })]
    internal static class P_NavPointSetPosition
    {
        static void Prefix(Vector3d position, BomberNavigation.NavigationPointType pointType, GameObject associatedObject)
        {
            try
            {
                var p = new BomberNavigation.NavigationPoint();
                p.m_position = position;
                p.m_navPointType = pointType;
                p.m_associatedObject = associatedObject;
                CombatSync.CaptureNavPoint(p);
            }
            catch { }
        }
    }
}
