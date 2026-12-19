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
        // v1.3.14 diagnostics (F8): fighter-hit routing (see OnFighterDamage) + target count
        public static int FighterHitOut, FighterHitDropped, FighterHitGhost, FighterHitLocal;
        public static int TargetListCount { get { try { return _targetList.Count; } catch { return 0; } } }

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
        private static readonly Dictionary<Type, FieldInfo> _startHpFields2 = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> _destroyedFields = new Dictionary<Type, FieldInfo>();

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
            // v1.3.11: BombBoat / FriendlyBoat call it m_startingHealth
            try
            {
                FieldInfo f2 = FieldOf(_startHpFields2, d.GetType(), "m_startingHealth");
                if (f2 != null)
                {
                    object v2 = f2.GetValue(d);
                    if (v2 is float && (float)v2 > 0f) return (float)v2;
                }
            }
            catch { }
            return 1f;
        }

        /// <summary>v1.3.11: non-null DamageSource for applying target damage.
        /// MissionTarget/MissionTargetDam ignore it, but BombBoat/FriendlyBoat call
        /// DamageEffects.DoDamageEffect(collider, ds, amt) which dereferences ds ->
        /// passing null threw before health was reduced. Shape None makes
        /// DoDamageEffect return immediately (no hit effect requested).</summary>
        private static DamageSource TargetDamageSource(Damageable d)
        {
            var ds = new DamageSource();
            try
            {
                ds.m_damageShapeEffect = DamageSource.DamageShape.None;
                ds.m_damageType = DamageSource.DamageType.Impact;
                if (d != null) ds.m_position = d.transform.position;
            }
            catch { }
            return ds;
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

            // v1.3.11: mission boats (escort objectives) are SmoothDamageable targets
            // too - they were not part of the target registry, so bomb / enemy damage
            // to a boat on one machine never reached the other (and the boat's
            // destruction triggers / objective state diverged).
            try
            {
                BombBoat[] boats = UnityEngine.Object.FindObjectsOfType<BombBoat>();
                if (boats != null)
                    for (int i = 0; i < boats.Length; i++) AddTarget(boats[i]);
            }
            catch { }
            try
            {
                FriendlyBoat[] fboats = UnityEngine.Object.FindObjectsOfType<FriendlyBoat>();
                if (fboats != null)
                    for (int i = 0; i < fboats.Length; i++) AddTarget(fboats[i]);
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

        // ------------------------------------------------------------------
        // v1.3.7: position-aware fighter identity
        //
        // The (wing index, fighter index) key only means the same aircraft while both
        // machines spawned the same waves in the same order. After a late join / a
        // wave mismatch the key points at another plane, so fighter damage could hit
        // the wrong fighter (or be dropped). From v1.3.7 the sender includes each
        // fighter's bomber-local position; the receiver picks the nearest fighter
        // within ~35 units (the two copies of one fighter are within a few units
        // thanks to the 10 Hz position sync; wingmen are ~50 apart). If nothing is
        // that close the fighter does not exist on this machine -> skip (do NOT
        // guess by key). Older senders (no positions) keep the old key lookup.
        // ------------------------------------------------------------------

        private const float FighterPosTolerance = 35f;

        private static bool TryFighterPos(FighterPlane fp, out float lx, out float ly, out float lz)
        {
            lx = 0f; ly = 0f; lz = 0f;
            try
            {
                GameObject bomber = CommandSync.Bomber();
                if (bomber == null || fp == null) return false;
                Vector3 l = bomber.transform.InverseTransformPoint(fp.transform.position);
                lx = l.x; ly = l.y; lz = l.z;
                return true;
            }
            catch { return false; }
        }

        private static FighterPlane ResolveFighterAt(ushort key, bool hasPos, float lx, float ly, float lz)
        {
            if (hasPos)
            {
                try
                {
                    GameObject bomber = CommandSync.Bomber();
                    if (bomber == null) return null;
                    Vector3 world = bomber.transform.TransformPoint(new Vector3(lx, ly, lz));
                    float tol2 = FighterPosTolerance * FighterPosTolerance;
                    FighterPlane best = null;
                    float bestD = tol2;
                    for (int pass = 0; pass < 2 && best == null; pass++)
                    {
                        for (int i = 0; i < _fighterList.Count; i++)
                        {
                            FighterPlane f = _fighterList[i];
                            if (f == null) continue;
                            float d = (f.transform.position - world).sqrMagnitude;
                            if (d < bestD) { bestD = d; best = f; }
                        }
                        if (best == null) { try { RefreshCache(true); } catch { } }
                    }
                    return best;   // null = not on this machine -> skip the entry
                }
                catch { return null; }
            }
            return ResolveFighter(key);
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

        /// <summary>
        /// v1.3.10: FighterPlane.Damage prefix. Returns true when the local hit may
        /// be applied (and captured), false when it must be dropped.
        ///
        /// Gunfire is simulated on BOTH machines when the turret has a crewman
        /// seated (StationGunner.Update auto-aims and fires; ApplyGuns skips a
        /// manned turret so it does not fight the local AI). Both machines' gunners
        /// fired real shots, each applied locally and reported to the other ->
        /// fighters took ~2x gun damage (same for spitfire support and collisions).
        /// Now the HOST's simulation is the only one that settles fighter damage:
        ///   * host: apply locally + report (KIND_DAMAGE, v1.3.7 position-tagged);
        ///   * guest: swallow its local hit and never report it; the host's damage
        ///     arrives through KIND_DAMAGE (10 Hz) / KIND_WORLD (4 Hz);
        ///     fail open (local single-player behaviour) when the host has been
        ///     silent for >3 s or we are not connected.
        /// Damage applied from a peer packet runs under _suppress/Applying -> allowed.
        /// </summary>
        public static bool OnFighterDamage(FighterPlane fp, float amount)
        {
            if (_suppress || ActionSync.Applying) return true;
            if (fp == null || amount <= 0f) return true;

            CoopPlugin plugin = Plugin();
            if (plugin == null) return true;            // offline / disconnected: local settlement

            if (!plugin.IsHost)
            {
                // v1.3.10: guest never reports fighter damage (host authoritative).
                // Fighters confirmed by the host's enemy snapshot are settled by the
                // host only -> swallow the local hit (fail open if the host is silent).
                // "Ghost" fighters (guest-only waves, not in the host's world) can
                // still be shot down locally so they are not immortal.
                if (StateSync.IsHostFighter(fp))
                {
                    bool failOpen = UnitSync.SinceHostPacket > 3f;
                    if (failOpen) FighterHitLocal++;
                    else FighterHitDropped++;
                    return failOpen;
                }
                FighterHitGhost++;
                return true;
            }

            ushort key = StateSync.FighterKey(fp);
            if (key == 0xFFFF) return true;             // not registered yet; the snapshot covers it

            float sum;
            _dmgFighters.TryGetValue(key, out sum);
            _dmgFighters[key] = sum + amount;
            FighterHitOut++;
            return true;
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
                // comparable, the wing/index key is. v1.3.7: also carry the
                // bomber-local position so the receiver can match by proximity when
                // the wing indices differ (late join / wave mismatch).
                ushort key = StateSync.FighterKey(fp);
                if (key == 0xFFFF) return;
                w.Byte(1);
                w.UShort(key);
                bool ok = TryFighterPos(fp, out float tlx, out float tly, out float tlz);
                w.Byte(ok ? (byte)1 : (byte)0);
                w.Float(tlx); w.Float(tly); w.Float(tlz);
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

            // v1.3.7: trailing positions for those fighters (absence = older sender).
            // [byte nF][per: ushort key, byte ok, float lx, ly, lz]
            w.Byte((byte)nF);
            for (int i = 0; i < nF; i++)
            {
                ushort key = fighterKeys[i];
                FighterPlane fp = null;
                try { fp = ResolveFighter(key); } catch { }
                bool ok = false; float lx = 0f, ly = 0f, lz = 0f;
                if (fp != null) ok = TryFighterPos(fp, out lx, out ly, out lz);
                w.UShort(key);
                w.Byte(ok ? (byte)1 : (byte)0);
                w.Float(lx); w.Float(ly); w.Float(lz);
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

            // v1.3.7: trailing fighter positions (same order/keys as the entries above)
            w.Byte((byte)nF);
            for (int i = 0; i < nF; i++)
            {
                FighterPlane fp = _fighterList[i];
                ushort key = 0xFFFF;
                bool ok = false; float lx = 0f, ly = 0f, lz = 0f;
                try
                {
                    if (fp != null)
                    {
                        key = StateSync.FighterKey(fp);
                        ok = TryFighterPos(fp, out lx, out ly, out lz);
                    }
                }
                catch { }
                w.UShort(key);
                w.Byte(ok ? (byte)1 : (byte)0);
                w.Float(lx); w.Float(ly); w.Float(lz);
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

                // v1.3.11: non-null DamageSource (BombBoat/FriendlyBoat dereference it)
                try { d.DamageGetPassthrough(amount, TargetDamageSource(d)); DmgIn++; }
                catch { }
            }

            int nF = r.Byte();
            ushort[] fKeys = new ushort[nF];
            float[] fAmts = new float[nF];
            for (int i = 0; i < nF; i++)
            {
                fKeys[i] = r.UShort();
                fAmts[i] = r.Float();
            }

            // v1.3.7: optional trailing fighter positions (sender >= 1.3.7)
            Dictionary<ushort, Vector3> fpos = null;
            bool hasPosBlock = false;
            try
            {
                if (r.HasMore)
                {
                    int nP = r.Byte();
                    fpos = new Dictionary<ushort, Vector3>();
                    for (int i = 0; i < nP; i++)
                    {
                        ushort k = r.UShort();
                        bool ok = r.Byte() != 0;
                        float px = r.Float(), py = r.Float(), pz = r.Float();
                        if (ok) fpos[k] = new Vector3(px, py, pz);
                    }
                    hasPosBlock = true;
                }
            }
            catch { fpos = null; hasPosBlock = false; }

            for (int i = 0; i < nF; i++)
            {
                ushort key = fKeys[i];
                float amount = fAmts[i];
                if (amount <= 0f) continue;

                FighterPlane fp;
                bool hasPos = false;
                Vector3 lp = Vector3.zero;
                if (hasPosBlock && fpos != null) hasPos = fpos.TryGetValue(key, out lp);
                if (hasPos)
                    fp = ResolveFighterAt(key, true, lp.x, lp.y, lp.z);
                else
                    fp = ResolveFighter(key);
                if (fp == null) continue;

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
                            d.DamageGetPassthrough(localNorm * total + 1f, TargetDamageSource(d));
                            WorldIn++;
                        }
                    }
                    else if (localNorm - hostNorm > 0.03f)
                    {
                        // Host is ahead of us: pull ourselves down. Never heal -
                        // damage is monotonic in this game.
                        d.DamageGetPassthrough((localNorm - hostNorm) * total, TargetDamageSource(d));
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
            ushort[] wKeys = new ushort[nF];
            byte[] wHp = new byte[nF];
            byte[] wFlags = new byte[nF];
            for (int i = 0; i < nF; i++)
            {
                wKeys[i] = r.UShort();
                wHp[i] = r.Byte();
                wFlags[i] = r.Byte();
            }

            // v1.3.7: optional trailing fighter positions (sender >= 1.3.7)
            Dictionary<ushort, Vector3> wPos = null;
            bool wHasPos = false;
            try
            {
                if (r.HasMore)
                {
                    int nP = r.Byte();
                    wPos = new Dictionary<ushort, Vector3>();
                    for (int i = 0; i < nP; i++)
                    {
                        ushort k = r.UShort();
                        bool ok = r.Byte() != 0;
                        float px = r.Float(), py = r.Float(), pz = r.Float();
                        if (ok) wPos[k] = new Vector3(px, py, pz);
                    }
                    wHasPos = true;
                }
            }
            catch { wPos = null; wHasPos = false; }

            for (int i = 0; i < nF; i++)
            {
                ushort key = wKeys[i];
                byte hp = wHp[i];
                byte flags = wFlags[i];

                if (key == 0xFFFF || hp == 255) continue;
                FighterPlane fp;
                bool hasPos = false;
                Vector3 lp = Vector3.zero;
                if (wHasPos && wPos != null) hasPos = wPos.TryGetValue(key, out lp);
                if (hasPos)
                    fp = ResolveFighterAt(key, true, lp.x, lp.y, lp.z);
                else
                    fp = ResolveFighter(key);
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
                FighterPlane fp;
                // v1.3.7: optional trailing fighter position (sender >= 1.3.7)
                bool hasPos = false;
                Vector3 lp = Vector3.zero;
                try
                {
                    if (r.HasMore)
                    {
                        bool ok = r.Byte() != 0;
                        float px = r.Float(), py = r.Float(), pz = r.Float();
                        if (ok) { hasPos = true; lp = new Vector3(px, py, pz); }
                    }
                }
                catch { hasPos = false; }
                if (hasPos) fp = ResolveFighterAt(key, true, lp.x, lp.y, lp.z);
                else fp = ResolveFighter(key);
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
                        // v1.3.17: CompleteObjective only marks the objective complete
                        // when m_countCompleted == m_countToComplete exactly (and bumps
                        // the count by 1 per call). Normalise the local count first so
                        // one call always lands the completion - a local count that was
                        // already at (or past) the target made the old loop spin 16
                        // times and never complete the objective.
                        try
                        {
                            int need = Mathf.Max(1, hit.m_countToComplete);
                            if (hit.m_countCompleted != need - 1)
                                hit.m_countCompleted = need - 1;
                        }
                        catch { }
                        for (int guard = 0; guard < 16 && !hit.m_complete && !hit.m_failed; guard++)
                            manager.CompleteObjective(hit);
                        ObjIn++;
                    }
                }
                catch { }
            }

            // v1.0.9: the host's "return to base / abort" toggle travels with the
            // objective snapshot, so a diverged abort state is pulled back to the
            // host (the event lane KIND_ABORT alone had no reconciliation).
            try
            {
                if (r.HasMore)
                {
                    bool hostAborted = r.Byte() != 0;
                    var mc = Singleton<MissionCoordinator>.Instance;
                    if (mc != null)
                    {
                        ResolveAbortField();
                        object cur = _fAborted != null ? _fAborted.GetValue(mc) : null;
                        bool local = cur is bool && (bool)cur;
                        if (local != hostAborted && _fAborted != null)
                        {
                            mc.SetAbort(hostAborted);
                            CoopPlugin.Log.LogInfo("Abort state reconciled to host: " + hostAborted);
                        }
                    }
                }
            }
            catch { }

            // v1.3.17: multi-count objective progress (the checklist shows
            // "m_countCompleted / m_countToComplete"; e.g. destroy-N-targets or
            // photo objectives). Without this the guest's counter stayed at 0/N
            // until the host completed the objective. Only written while the local
            // objective is still open, and clamped below the target so the next
            // completion packet still lands in one CompleteObjective call.
            try
            {
                if (r.HasMore)
                {
                    int nC = r.Byte();
                    for (int i = 0; i < nC; i++)
                    {
                        uint id = r.UInt();
                        byte done = r.Byte();
                        byte fail = r.Byte();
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
                            if (!hit.m_complete && !hit.m_failed)
                            {
                                int need = Mathf.Max(1, hit.m_countToComplete);
                                int want = Mathf.Clamp(done, 0, need - 1);
                                if (hit.m_countCompleted != want) hit.m_countCompleted = want;
                                int needFail = Mathf.Max(1, hit.m_countToFail);
                                int wantFail = Mathf.Clamp(fail, 0, needFail);
                                if (hit.m_countFailed != wantFail) hit.m_countFailed = wantFail;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static System.Reflection.FieldInfo _fAborted;
        private static bool _abortedFieldResolved;

        private static void ResolveAbortField()
        {
            if (_abortedFieldResolved) return;
            _abortedFieldResolved = true;
            try { _fAborted = AccessTools.Field(typeof(MissionCoordinator), "m_abortedMission"); } catch { }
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

            // v1.0.9: host's abort/return toggle, reconciled by ApplyObjectives.
            byte aborted = 0;
            try
            {
                var mc = Singleton<MissionCoordinator>.Instance;
                if (mc != null)
                {
                    ResolveAbortField();
                    if (_fAborted != null)
                    {
                        object v = _fAborted.GetValue(mc);
                        aborted = (v is bool && (bool)v) ? (byte)1 : (byte)0;
                    }
                    else if (!mc.IsOutwardJourney())
                    {
                        aborted = 1;
                    }
                }
            }
            catch { }
            w.Byte(aborted);

            // v1.3.17: multi-count progress block (trailing; older readers ignore).
            // [byte n][per: uint id, byte countCompleted, byte countFailed]
            w.Byte((byte)n);
            for (int i = 0; i < n; i++)
            {
                ObjectiveManager.Objective o = list[i];
                w.UInt(o != null ? ObjectiveId(o) : 0);
                w.Byte(o != null ? (byte)Mathf.Clamp(o.m_countCompleted, 0, 255) : (byte)0);
                w.Byte(o != null ? (byte)Mathf.Clamp(o.m_countFailed, 0, 255) : (byte)0);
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

    /// <summary>v1.3.11: mission boats (escort objectives) are targets too.</summary>
    [HarmonyPatch(typeof(BombBoat), "DamageGetPassthrough")]
    internal static class P_BombBoatDamage
    {
        static void Prefix(BombBoat __instance, float amt)
        {
            try { CombatSync.CaptureTargetDamage(__instance, amt); } catch { }
        }
    }

    [HarmonyPatch(typeof(FriendlyBoat), "DamageGetPassthrough")]
    internal static class P_FriendlyBoatDamage
    {
        static void Prefix(FriendlyBoat __instance, float amt)
        {
            try { CombatSync.CaptureTargetDamage(__instance, amt); } catch { }
        }
    }

    [HarmonyPatch(typeof(FighterPlane), "Damage")]
    internal static class P_FighterDamage
    {
        // v1.3.10: returns false to drop the guest's local copy of a fighter hit
        static bool Prefix(FighterPlane __instance, float amt)
        {
            try { return CombatSync.OnFighterDamage(__instance, amt); } catch { return true; }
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
