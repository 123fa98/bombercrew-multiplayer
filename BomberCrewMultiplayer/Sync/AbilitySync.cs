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
    /// Support-ability state sync (v0.9.1).
    ///
    /// Every ability in the game - gunner focus / defensive fire / ammo types /
    /// missile, radio intel / auto-tag / spitfires, engineer lean+rich boost,
    /// bomb-aimer photo, and the three evasive manoeuvres - is the same object:
    /// a <c>SkillRefreshTimer.SkillTimer</c> with
    ///   m_inUseTimer / m_inUseStart          how long the buff still lasts
    ///   m_rechargingTimer / m_rechargeStart  cooldown left
    ///   m_isActive / m_isDone                state flags
    ///
    /// Until now only the *call* was replayed (ActionSync), and every one of those
    /// calls sits behind guards:
    ///
    ///     if (m_focusTimer.CanStart() &amp;&amp; ...)            // peer may be mid-cooldown
    ///     GetCurrentCrewman().GetCrewman()                 // peer's seat may be empty
    ///     IsUnlocked(skill, crewman)                       // career may differ
    ///
    /// So the sender got a running buff and the peer got nothing: no cooldown
    /// sweep, no "active" glow, and - because the buff is read straight off the
    /// timer (StationGunner reads m_focusTimer.IsActive() when aiming, boost reads
    /// m_leanBoostTimer, and so on) - different accuracy, different boost, different
    /// everything on the two screens.
    ///
    /// This channel therefore syncs the timer itself, not the button:
    ///
    ///   OP_START   a timer started; both sides run it with identical durations
    ///   OP_CANCEL  FinishEarly (electric failure, early release, manual abort)
    ///   OP_STATE   host -> guest 2 Hz drift correction (remaining seconds only)
    ///
    /// Identity is (owner, slot): owner 0 is BomberState, owners 1..n are the
    /// bomber's stations ordered by their path relative to the bomber root; slot is
    /// the FieldInfo index after sorting the owner's SkillTimer fields by name. Both
    /// instances run the same build, so the mapping is identical without shipping
    /// hard-coded tables that rot at the next patch.
    /// </summary>
    internal static class AbilitySync
    {
        public const byte KIND_ABILITY = 48;

        private const byte OP_START = 0;
        private const byte OP_CANCEL = 1;
        private const byte OP_STATE = 2;

        public static int StartsOut, StartsIn, StatesIn, CancelOut, CancelIn, Failures;

        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private class SlotRef
        {
            public object Owner;
            public FieldInfo TimerField;
            public byte OwnerKind;
            public byte OwnerIdx;
            public byte Slot;
        }

        private static readonly List<SlotRef> _slots = new List<SlotRef>();
        private static readonly Dictionary<object, SlotRef> _byTimer = new Dictionary<object, SlotRef>();
        private static readonly Dictionary<string, float> _localStartAt = new Dictionary<string, float>();

        /// <summary>
        /// Slots whose activation spawns a world object that a timer cannot recreate:
        /// requesting Spitfire support instantiates three friendly aircraft. The flag
        /// records that a replayed remote command already produced the object, so the
        /// timer packet that follows must not spawn a second flight.
        /// </summary>
        private static readonly Dictionary<string, float> _effectDone = new Dictionary<string, float>();

        /// <summary>Last seen "buff running" state per slot (transition detector).</summary>
        private static readonly Dictionary<string, bool> _activeCache = new Dictionary<string, bool>();

        /// <summary>True when this side started the ability and therefore owns its end.</summary>
        private static readonly Dictionary<string, bool> _ownedBySelf = new Dictionary<string, bool>();

        private static string _cacheOwner = "";
        private static float _cacheAge = 999f;
        private static float _stateTimer;
        private static bool _applying;

        // SkillTimer internals, resolved once.
        private static FieldInfo _fInUse, _fInUseStart, _fRecharge, _fRechargeStart, _fActive, _fDone;
        private static MethodInfo _mStart, _mFinishEarly, _mIsActive;
        private static bool _membersReady;

        public static bool IsKind(byte kind)
        {
            return kind == KIND_ABILITY;
        }

        private static void Warn(string msg)
        {
            if (CoopPlugin.Log != null) CoopPlugin.Log.LogWarning("AbilitySync " + msg);
        }

        private static CoopPlugin Plugin()
        {
            CoopPlugin p = CoopPlugin.Local;
            return p != null && p.IsOnline ? p : null;
        }

        private static bool IsHost()
        {
            CoopPlugin p = CoopPlugin.Local;
            return p != null && p.IsOnline && p.IsHost;
        }

        private static void ResolveMembers()
        {
            if (_membersReady) return;
            _membersReady = true;
            Type t = typeof(SkillRefreshTimer.SkillTimer);
            try { _fInUse = AccessTools.Field(t, "m_inUseTimer"); } catch { }
            try { _fInUseStart = AccessTools.Field(t, "m_inUseStart"); } catch { }
            try { _fRecharge = AccessTools.Field(t, "m_rechargingTimer"); } catch { }
            try { _fRechargeStart = AccessTools.Field(t, "m_rechargeStart"); } catch { }
            try { _fActive = AccessTools.Field(t, "m_isActive"); } catch { }
            try { _fDone = AccessTools.Field(t, "m_isDone"); } catch { }
            try { _mStart = t.GetMethod("Start", new Type[] { typeof(float), typeof(float) }); } catch { }
            try { _mFinishEarly = t.GetMethod("FinishEarly", new Type[0]); } catch { }
            try { _mIsActive = t.GetMethod("IsActive", new Type[0]); } catch { }
        }

        // ------------------------------------------------------------------
        // registry
        // ------------------------------------------------------------------

        private static string CurrentBomberKey()
        {
            try
            {
                var b = CommandSync.Bomber();
                return b == null ? "" : b.GetInstanceID().ToString();
            }
            catch { return ""; }
        }

        private static void Rebuild(bool force)
        {
            string key = CurrentBomberKey();
            if (string.IsNullOrEmpty(key)) return;
            if (!force && key == _cacheOwner && _cacheAge < 2f) return;

            _cacheOwner = key;
            _cacheAge = 0f;
            _slots.Clear();
            _byTimer.Clear();
            _activeCache.Clear();
            _ownedBySelf.Clear();

            // owner 0: the aircraft's own manoeuvres (corkscrew / dive / flak evade)
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                var bs = systems != null ? systems.GetBomberState() : null;
                if (bs != null) AddOwner(bs, 0, 0, CommandSync.Bomber().transform);
            }
            catch { }

            // owners 1..n: stations, ordered by path relative to the bomber root
            GameObject bomber = CommandSync.Bomber();
            Station[] stations = null;
            try { stations = bomber.GetComponentsInChildren<Station>(true); } catch { }
            if (stations != null)
            {
                List<Station> list = new List<Station>();
                List<string> keys = new List<string>();
                for (int i = 0; i < stations.Length; i++)
                {
                    if (stations[i] == null) continue;
                    list.Add(stations[i]);
                    keys.Add(ItemPath.Rel(bomber.transform, stations[i].transform));
                }
                keys.Sort(string.CompareOrdinal);

                List<Station> ordered = new List<Station>();
                for (int k = 0; k < keys.Count; k++)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] == null) continue;
                        if (ItemPath.Rel(bomber.transform, list[i].transform) == keys[k])
                        {
                            ordered.Add(list[i]);
                            list.RemoveAt(i);
                            break;
                        }
                    }
                }

                for (int i = 0; i < ordered.Count && i < 250; i++)
                    AddOwner(ordered[i], 1, (byte)i, bomber.transform);
            }
        }

        private static void AddOwner(object owner, byte kind, byte idx, Transform bomberRoot)
        {
            if (owner == null) return;

            FieldInfo[] fields;
            try { fields = owner.GetType().GetFields(AnyInstance); }
            catch { return; }

            List<FieldInfo> timers = new List<FieldInfo>();
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(SkillRefreshTimer.SkillTimer)) timers.Add(fields[i]);
            }
            if (timers.Count == 0) return;
            timers.Sort(delegate (FieldInfo a, FieldInfo b) { return string.CompareOrdinal(a.Name, b.Name); });

            for (int i = 0; i < timers.Count; i++)
            {
                var s = new SlotRef();
                s.Owner = owner;
                s.TimerField = timers[i];
                s.OwnerKind = kind;
                s.OwnerIdx = idx;
                s.Slot = (byte)i;
                _slots.Add(s);

                object timer = null;
                try { timer = timers[i].GetValue(owner); } catch { }
                if (timer != null && !_byTimer.ContainsKey(timer)) _byTimer[timer] = s;
            }
        }

        private static SlotRef Find(object timer)
        {
            if (timer == null) return null;
            SlotRef s;
            if (_byTimer.TryGetValue(timer, out s) && s != null && s.Owner != null) return s;

            Rebuild(true);
            if (_byTimer.TryGetValue(timer, out s) && s != null && s.Owner != null) return s;
            return null;
        }

        private static object ResolveTimer(byte ownerKind, byte ownerIdx, byte slot)
        {
            Rebuild(false);
            for (int i = 0; i < _slots.Count; i++)
            {
                SlotRef s = _slots[i];
                if (s.OwnerKind != ownerKind || s.OwnerIdx != ownerIdx || s.Slot != slot) continue;
                if (s.Owner == null) continue;
                try { return s.TimerField.GetValue(s.Owner); }
                catch { return null; }
            }
            return null;
        }

        // ------------------------------------------------------------------
        // capture
        // ------------------------------------------------------------------

        public static void CaptureStart(SkillRefreshTimer.SkillTimer timer, float useTime, float rechargeTime)
        {
            if (_applying) return;
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            SlotRef s = Find(timer);
            if (s == null) return;

            string key = SlotKey(s);

            if (ActionSync.Applying)
            {
                // This start came from replaying the peer's own command: the timer is
                // already correct locally and the origin side owns the broadcast. Note
                // that any world effect has been produced, so the following timer
                // packet does not create it twice.
                _effectDone[key] = Time.realtimeSinceStartup;
                return;
            }

            var w = new PayloadWriter();
            w.Byte(KIND_ABILITY);
            w.Byte(OP_START);
            w.Byte(s.OwnerKind);
            w.Byte(s.OwnerIdx);
            w.Byte(s.Slot);
            w.Float(useTime);
            w.Float(rechargeTime);
            plugin.SendCommand(w.ToArray());

            _localStartAt[key] = Time.realtimeSinceStartup;
            _ownedBySelf[key] = true;
            _activeCache[key] = true;
            StartsOut++;
        }

        public static void CaptureCancel(SkillRefreshTimer.SkillTimer timer)
        {
            if (_applying || ActionSync.Applying) return;
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            SlotRef s = Find(timer);
            if (s == null) return;

            // v1.3.20: Game code calls FinishEarly() on timers that are ALREADY
            // inactive every frame — StationGunner.Update's "no crewman seated"
            // branch ends 6 timers per turret per frame (and the radio/engineer
            // stations do the same). Broadcasting each one flooded the peer with
            // ~1500+ OP_CANCEL/s the moment the host entered a mission and starved
            // its main thread -> "开始游戏后客户端未响应" (the guest inbox loop never
            // drained, the window froze). Only a real active -> inactive end is
            // news: when the transition cache knows the timer was already inactive,
            // this FinishEarly() is a no-op and is not broadcast.
            string key = SlotKey(s);
            bool wasActive;
            if (_activeCache.TryGetValue(key, out wasActive) && !wasActive)
                return;
            _activeCache[key] = false;
            _ownedBySelf[key] = false;

            var w = new PayloadWriter();
            w.Byte(KIND_ABILITY);
            w.Byte(OP_CANCEL);
            w.Byte(s.OwnerKind);
            w.Byte(s.OwnerIdx);
            w.Byte(s.Slot);
            plugin.SendCommand(w.ToArray());
            CancelOut++;
        }

        private static string SlotKey(SlotRef s)
        {
            return s.OwnerKind + ":" + s.OwnerIdx + ":" + s.Slot;
        }

        /// <summary>Slots whose activation has a side effect a timer cannot rebuild.</summary>
        private static void RunEffectIfNeeded(SlotRef s, string key)
        {
            float done;
            if (_effectDone.TryGetValue(key, out done) && Time.realtimeSinceStartup - done < 1.5f) return;

            string field = s.TimerField != null ? s.TimerField.Name : "";
            try
            {
                if (field == "m_spitfireSkillTimer")
                {
                    // Bypasses CanStart / crewman / unlock checks on purpose: the peer
                    // already decided this ability fires, it just cannot satisfy the
                    // guards of its own copy of the station.
                    var radio = s.Owner as StationRadioOperator;
                    if (radio != null) radio.DoSpitfiresNoTimer();
                }
            }
            catch (Exception e)
            {
                if (Failures++ < 5) Warn("effect " + field + ": " + e.Message);
            }
        }

        // ------------------------------------------------------------------
        // tick: host publishes a slow drift correction
        // ------------------------------------------------------------------

        public static void Tick(float dt)
        {
            try
            {
                CoopPlugin plugin = Plugin();
                if (plugin == null) return;

                _cacheAge += dt;
                Rebuild(false);
                if (_slots.Count == 0) return;

                ResolveMembers();
                DetectTransitions();

                if (!IsHost()) return;

                _stateTimer += dt;
                if (_stateTimer < 0.5f) return;
                _stateTimer = 0f;

                // PayloadWriter cannot seek, so collect the live rows first and
                // write the count in front of them afterwards.
                List<SlotRef> live = new List<SlotRef>();
                List<float> inUseVals = new List<float>();
                List<float> rechargeVals = new List<float>();
                List<byte> flagVals = new List<byte>();

                for (int i = 0; i < _slots.Count && live.Count < 200; i++)
                {
                    SlotRef s = _slots[i];
                    object timer = null;
                    try { timer = s.TimerField.GetValue(s.Owner); } catch { }
                    if (timer == null) continue;

                    float inUse = Read(_fInUse, timer);
                    float recharge = Read(_fRecharge, timer);
                    bool active = ReadBool(_fActive, timer);
                    bool done = ReadBool(_fDone, timer);
                    if (!active && recharge <= 0f && !done) continue;

                    live.Add(s);
                    inUseVals.Add(inUse);
                    rechargeVals.Add(recharge);
                    flagVals.Add((byte)((active ? 1 : 0) | (done ? 2 : 0)));
                }
                if (live.Count == 0) return;

                var w = new PayloadWriter();
                w.Byte(KIND_ABILITY);
                w.Byte(OP_STATE);
                w.Byte((byte)live.Count);
                for (int i = 0; i < live.Count; i++)
                {
                    w.Byte(live[i].OwnerKind);
                    w.Byte(live[i].OwnerIdx);
                    w.Byte(live[i].Slot);
                    w.Float(inUseVals[i]);
                    w.Float(rechargeVals[i]);
                    w.Byte(flagVals[i]);
                }
                plugin.SendCommand(w.ToArray());
            }
            catch (Exception e)
            {
                if (Failures++ < 5) Warn("tick: " + e.Message);
            }
        }

        /// <summary>
        /// Safety net for the Harmony hooks: Mono may inline a four-assignment
        /// method like SkillTimer.Start, in which case the detour never runs. Watching
        /// the public state flip (inactive -> active) catches every activation anyway,
        /// including the ones that never call Start again on this side.
        /// </summary>
        private static void DetectTransitions()
        {
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            for (int i = 0; i < _slots.Count; i++)
            {
                SlotRef s = _slots[i];
                object timer = null;
                try { timer = s.TimerField.GetValue(s.Owner); } catch { }
                if (timer == null) continue;

                string key = SlotKey(s);
                bool active = ReadBool(_fActive, timer);
                bool was;
                if (!_activeCache.TryGetValue(key, out was))
                {
                    _activeCache[key] = active;
                    continue;                      // first sighting: only record
                }
                if (active == was) continue;
                _activeCache[key] = active;

                bool mine;
                _ownedBySelf.TryGetValue(key, out mine);

                if (active)
                {
                    if (mine) continue;            // the Start hook already broadcast it

                    float useTime = Read(_fInUseStart, timer);
                    float rechargeTime = Read(_fRechargeStart, timer);
                    if (useTime <= 0f) useTime = Read(_fInUse, timer);
                    if (rechargeTime <= 0f) rechargeTime = Read(_fRecharge, timer);

                    var w = new PayloadWriter();
                    w.Byte(KIND_ABILITY);
                    w.Byte(OP_START);
                    w.Byte(s.OwnerKind);
                    w.Byte(s.OwnerIdx);
                    w.Byte(s.Slot);
                    w.Float(useTime);
                    w.Float(rechargeTime);
                    plugin.SendCommand(w.ToArray());
                    _ownedBySelf[key] = true;
                    StartsOut++;
                }
                else if (mine)
                {
                    var w = new PayloadWriter();
                    w.Byte(KIND_ABILITY);
                    w.Byte(OP_CANCEL);
                    w.Byte(s.OwnerKind);
                    w.Byte(s.OwnerIdx);
                    w.Byte(s.Slot);
                    plugin.SendCommand(w.ToArray());
                    _ownedBySelf[key] = false;
                    CancelOut++;
                }
            }
        }

        private static float Read(FieldInfo f, object o)
        {
            if (f == null) return 0f;
            try
            {
                object v = f.GetValue(o);
                return v is float ? (float)v : 0f;
            }
            catch { return 0f; }
        }

        private static bool ReadBool(FieldInfo f, object o)
        {
            if (f == null) return false;
            try
            {
                object v = f.GetValue(o);
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------
        // inbound
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;

            var r = new PayloadReader(payload);
            byte kind = r.Byte();
            if (kind != KIND_ABILITY) return;

            ResolveMembers();

            bool prevApplying = ActionSync.Applying;
            ActionSync.Applying = true;
            _applying = true;
            try
            {
                byte op = r.Byte();
                switch (op)
                {
                    case OP_START: ApplyStart(r); break;
                    case OP_CANCEL: ApplyCancel(r); break;
                    case OP_STATE: ApplyState(r); break;
                }
            }
            catch (Exception e)
            {
                if (Failures++ < 10) Warn("apply: " + e.Message);
            }
            finally
            {
                _applying = false;
                ActionSync.Applying = prevApplying;
            }
        }

        private static void ApplyStart(PayloadReader r)
        {
            byte ownerKind = r.Byte();
            byte ownerIdx = r.Byte();
            byte slot = r.Byte();
            float useTime = r.Float();
            float rechargeTime = r.Float();

            string key = ownerKind + ":" + ownerIdx + ":" + slot;
            float local;
            if (_localStartAt.TryGetValue(key, out local) && Time.realtimeSinceStartup - local < 0.35f)
                return;                                   // we are the source of this start

            object timer = ResolveTimer(ownerKind, ownerIdx, slot);
            if (timer == null || _mStart == null) return;

            bool started = false;
            try
            {
                _mStart.Invoke(timer, new object[] { useTime, rechargeTime });
                _ownedBySelf[key] = false;
                _activeCache[key] = true;
                StartsIn++;
                started = true;
            }
            catch { }
            if (!started) return;

            // Timers alone cannot spawn aircraft: replay the side effect for the few
            // abilities that create world objects, unless a replayed command already
            // did it on this side.
            SlotRef s = null;
            for (int i = 0; i < _slots.Count; i++)
            {
                if (_slots[i].OwnerKind == ownerKind && _slots[i].OwnerIdx == ownerIdx && _slots[i].Slot == slot)
                {
                    s = _slots[i];
                    break;
                }
            }
            if (s != null) RunEffectIfNeeded(s, key);
        }

        private static void ApplyCancel(PayloadReader r)
        {
            byte ownerKind = r.Byte();
            byte ownerIdx = r.Byte();
            byte slot = r.Byte();

            object timer = ResolveTimer(ownerKind, ownerIdx, slot);
            if (timer == null || _mFinishEarly == null) return;

            // v1.3.20: an OP_CANCEL for a timer that is not active here is a no-op;
            // skip the FinishEarly call altogether (a flood of stale cancels from an
            // older host would otherwise still run game code every message).
            try
            {
                if (_mIsActive != null)
                {
                    object act = _mIsActive.Invoke(timer, null);
                    if (act is bool && !(bool)act) return;
                }
            }
            catch { }

            try
            {
                _mFinishEarly.Invoke(timer, null);
                CancelIn++;
            }
            catch { }
        }

        private static void ApplyState(PayloadReader r)
        {
            int n = r.Byte();
            for (int i = 0; i < n; i++)
            {
                byte ownerKind = r.Byte();
                byte ownerIdx = r.Byte();
                byte slot = r.Byte();
                float inUse = r.Float();
                float recharge = r.Float();
                byte flags = r.Byte();

                object timer = ResolveTimer(ownerKind, ownerIdx, slot);
                if (timer == null) continue;

                // The guest never drives these: pull the remaining times towards the
                // host's numbers, but only when the gap is actually visible (0.5 s),
                // so a stable timer is not rewritten every packet.
                float localInUse = Read(_fInUse, timer);
                float localRecharge = Read(_fRecharge, timer);
                bool localActive = ReadBool(_fActive, timer);
                bool netActive = (flags & 1) != 0;

                bool big = Math.Abs(localInUse - inUse) > 0.5f
                        || Math.Abs(localRecharge - recharge) > 0.5f
                        || localActive != netActive;
                if (!big) continue;

                try
                {
                    if (_fInUse != null) _fInUse.SetValue(timer, inUse);
                    if (_fRecharge != null) _fRecharge.SetValue(timer, recharge);
                    if (_fActive != null) _fActive.SetValue(timer, netActive);
                    if (_fDone != null) _fDone.SetValue(timer, (flags & 2) != 0);

                    // Keep the "start" references sane so the normalised progress
                    // bar does not divide by zero on the receiving side.
                    if (inUse > 0f && _fInUseStart != null && Read(_fInUseStart, timer) <= 0f)
                        _fInUseStart.SetValue(timer, inUse);
                    if (recharge > 0f && _fRechargeStart != null && Read(_fRechargeStart, timer) <= 0f)
                        _fRechargeStart.SetValue(timer, recharge);

                    StatesIn++;
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Installed by reflection rather than [HarmonyPatch], so a failure here cannot
    /// abort the whole PatchAll sweep (which would silently kill every other sync).
    /// </summary>
    internal static class AbilityPatches
    {
        public static int Install(Harmony harmony)
        {
            Type t = typeof(SkillRefreshTimer.SkillTimer);
            int n = 0;

            MethodInfo start = null;
            MethodInfo finish = null;
            try { start = t.GetMethod("Start", new Type[] { typeof(float), typeof(float) }); } catch { }
            try { finish = t.GetMethod("FinishEarly", new Type[0]); } catch { }

            try
            {
                if (start != null)
                {
                    var post = new HarmonyMethod(typeof(AbilityPatches).GetMethod("StartPost",
                        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));
                    harmony.Patch(start, null, post);
                    n++;
                }
            }
            catch (Exception e)
            {
                if (CoopPlugin.Log != null) CoopPlugin.Log.LogWarning("Ability start hook failed: " + e.Message);
            }

            try
            {
                if (finish != null)
                {
                    var post = new HarmonyMethod(typeof(AbilityPatches).GetMethod("CancelPost",
                        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));
                    harmony.Patch(finish, null, post);
                    n++;
                }
            }
            catch (Exception e)
            {
                if (CoopPlugin.Log != null) CoopPlugin.Log.LogWarning("Ability cancel hook failed: " + e.Message);
            }

            return n;
        }

        // invoked by Harmony
        private static void StartPost(SkillRefreshTimer.SkillTimer __instance, float useTime, float rechargeTime)
        {
            try { AbilitySync.CaptureStart(__instance, useTime, rechargeTime); } catch { }
        }

        private static void CancelPost(SkillRefreshTimer.SkillTimer __instance)
        {
            try { AbilitySync.CaptureCancel(__instance); } catch { }
        }
    }
}
