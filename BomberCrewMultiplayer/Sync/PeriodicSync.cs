using System;
using System.Reflection;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// v1.1.1: low-frequency host→guest reconciliation of the continuous / slow
    /// state that event lanes cannot keep in lockstep:
    ///
    ///   * fuel levels of both tanks + leak flags (fuel burns continuously and the
    ///     transfer replica runs on each machine separately),
    ///   * station lock bitmask (pilot panel lock toggle is event-driven; this pulls
    ///     a diverged lock back to the host),
    ///   * missile launcher counters (missiles fired / index) so a missed or
    ///     guarded mention cannot leave the two launchers out of step.
    ///
    /// One tiny packet (kind 38) at ~1 Hz. It is purely additive: older builds
    /// ignore an unknown kind, newer builds simply never receive one from an old host.
    ///
    /// Wire (MSG_CMD, kind 38):
    ///   [byte kind=38][float fuel0][float fuel1][byte leakFlags]
    ///   [ushort stationLockMask][byte missileNum][byte missileIndex]
    ///   (missileNum/missileIndex = 255 when the bomber has no launcher)
    ///   v1.3.1 (appended): [byte engineCount][per engine: byte onFire, byte intensity]
    ///   v1.3.2 (appended): [byte areaCount][per area: byte onFire, byte intensity, byte centre]
    ///   v1.3.4 (appended): [byte sysFlags]  (hydraulics/oxygen/electrical broken+unreliable,
    ///                       same bit layout as ForceSync's system flags)
    ///   v1.3.5 (appended): [byte feedCount][per feed: byte infinite, int current, int belts]
    ///   v1.3.8 (appended): [int waveReached][int wavesCompleted][int totalScore]
    ///                       (EndlessModeGameFlow.EndlessModeResult — host authoritative)
    /// </summary>
    internal static class PeriodicSync
    {
        public const byte KIND_AIRCRAFT = 38;

        public static int Sent;
        public static int Applied;
        public static int Failures;

        private static float _timer;

        public static bool IsKind(byte kind)
        {
            return kind == KIND_AIRCRAFT;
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

        // ------------------------------------------------------------------
        // shared helpers (also used by ForceSync)
        // ------------------------------------------------------------------

        public static ushort BuildStationLockMask(BomberSystems systems)
        {
            ushort mask = 0;
            if (systems == null) return 0;
            try
            {
                foreach (BomberSystems.StationType t in Enum.GetValues(typeof(BomberSystems.StationType)))
                {
                    if ((int)t >= 16) continue;
                    try
                    {
                        Station st = systems.GetStationFor(t);
                        if (st != null && st.IsLockedInStation()) mask |= (ushort)(1 << (int)t);
                    }
                    catch { }
                }
            }
            catch { }
            return mask;
        }

        public static void ApplyStationLockMask(BomberSystems systems, ushort mask)
        {
            if (systems == null) return;
            try
            {
                foreach (BomberSystems.StationType t in Enum.GetValues(typeof(BomberSystems.StationType)))
                {
                    int bit = (int)t;
                    if (bit >= 16) continue;
                    try
                    {
                        Station st = systems.GetStationFor(t);
                        if (st == null) continue;
                        bool want = (mask & (1 << bit)) != 0;
                        if (st.IsLockedInStation() != want) st.SetLockedInStation(want);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static FieldInfo _fNumMissiles, _fMissileIndex, _fMissileHierarchies;
        private static bool _missileFieldsResolved;

        private static void ResolveMissileFields()
        {
            if (_missileFieldsResolved) return;
            _missileFieldsResolved = true;
            try { _fNumMissiles = AccessTools.Field(typeof(BomberMissileLauncher), "m_numMissiles"); } catch { }
            try { _fMissileIndex = AccessTools.Field(typeof(BomberMissileLauncher), "m_currentMissileIndex"); } catch { }
            try { _fMissileHierarchies = AccessTools.Field(typeof(BomberMissileLauncher), "m_missileHierarchies"); } catch { }
        }

        private static BomberMissileLauncher FindLauncher(BomberSystems systems)
        {
            try
            {
                if (systems == null) return null;
                BomberMissileLauncher[] all = systems.GetComponentsInChildren<BomberMissileLauncher>(true);
                if (all != null && all.Length > 0) return all[0];
            }
            catch { }
            return null;
        }

        public static void BuildMissileState(BomberSystems systems, out byte num, out byte index)
        {
            num = 255;
            index = 255;
            ResolveMissileFields();
            try
            {
                BomberMissileLauncher l = FindLauncher(systems);
                if (l == null || _fNumMissiles == null || _fMissileIndex == null) return;
                object n = _fNumMissiles.GetValue(l);
                object i = _fMissileIndex.GetValue(l);
                num = n is int ? (byte)Mathf.Clamp((int)n, 0, 254) : (byte)255;
                index = i is int ? (byte)Mathf.Clamp((int)i, 0, 254) : (byte)255;
            }
            catch
            {
                num = 255;
                index = 255;
            }
        }

        public static void ApplyMissileState(BomberSystems systems, byte num, byte index)
        {
            if (num == 255 || index == 255) return;
            ResolveMissileFields();
            try
            {
                BomberMissileLauncher l = FindLauncher(systems);
                if (l == null || _fNumMissiles == null || _fMissileIndex == null) return;

                bool changed = false;
                object curN = _fNumMissiles.GetValue(l);
                object curI = _fMissileIndex.GetValue(l);
                if (!(curN is int) || (int)curN != num) { _fNumMissiles.SetValue(l, (int)num); changed = true; }
                if (!(curI is int) || (int)curI != index) { _fMissileIndex.SetValue(l, (int)index); changed = true; }

                if (changed && _fMissileHierarchies != null)
                {
                    try
                    {
                        GameObject[] h = _fMissileHierarchies.GetValue(l) as GameObject[];
                        if (h != null)
                        {
                            int total = num + index;
                            for (int i = 0; i < h.Length; i++)
                            {
                                bool active = i >= index && i < total;
                                if (h[i] != null && h[i].activeSelf != active) h[i].SetActive(active);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // v1.3.1: engine fire state
        //
        // Engine fire ignition is a RANDOM roll inside Engine.DamageUpdate
        // (m_fireChanceMax * (1 - health) [x2 if incendiary], Random.Range(0,1)).
        // Each machine applies every hull hit locally, so the same hit can light
        // a fire on the host and not on the guest (or vice versa), and the fire
        // then burns health differently on both sides. Fire DoT is simulated
        // locally (not via DamageGetPassthrough), so a synced fire keeps the
        // health in step. The host therefore broadcasts every engine's fire state
        // in the 1 Hz reconciliation packet and the guest mirrors it:
        //   * host fire, guest not        -> ignite exactly like DamageUpdate does
        //                                    (FX instance, layer, amount) - No random roll
        //   * host not on fire, guest on  -> PutOutFire (game's own extinguish path)
        //   * both on fire                -> pull the intensity to the host's
        // ------------------------------------------------------------------

        private static FieldInfo _fEngOnFire, _fEngFireAmount, _fEngFireFX,
            _fEngFireInstance, _fEngMesh;
        private static bool _engFireFieldsResolved;

        private static void ResolveEngineFireFields()
        {
            if (_engFireFieldsResolved) return;
            _engFireFieldsResolved = true;
            try { _fEngOnFire = AccessTools.Field(typeof(Engine), "m_isOnFire"); } catch { }
            try { _fEngFireAmount = AccessTools.Field(typeof(Engine), "m_fireAmount"); } catch { }
            try { _fEngFireFX = AccessTools.Field(typeof(Engine), "m_engineFireFX"); } catch { }
            try { _fEngFireInstance = AccessTools.Field(typeof(Engine), "m_fireFXInstance"); } catch { }
            try { _fEngMesh = AccessTools.Field(typeof(Engine), "m_engineMesh"); } catch { }
        }

        private static void SetLayerRecursively(GameObject obj, int layer)
        {
            if (obj == null) return;
            obj.layer = layer;
            Transform t = obj.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                Transform c = t.GetChild(i);
                if (c != null) SetLayerRecursively(c.gameObject, layer);
            }
        }

        /// <summary>Mirror one engine's fire state to the host's. Shared with ForceSync.</summary>
        public static void EnsureEngineFire(Engine e, bool onFire, float amount)
        {
            if (e == null) return;
            try
            {
                ResolveEngineFireFields();
                bool cur = false;
                try { cur = e.IsOnFire(); } catch { }

                if (onFire == cur)
                {
                    if (onFire && amount >= 0f && _fEngFireAmount != null)
                    {
                        try
                        {
                            object v = _fEngFireAmount.GetValue(e);
                            float curAmt = v is float ? (float)v : 0.1f;
                            if (Mathf.Abs(curAmt - amount) > 0.12f)
                                _fEngFireAmount.SetValue(e, Mathf.Clamp(amount, 0.1f, 1f));
                        }
                        catch { }
                    }
                    return;
                }

                if (!onFire)
                {
                    // game's own extinguish path (fades the FX out over 5 s)
                    try { e.PutOutFire(9999f); } catch { }
                    try
                    {
                        if (e.IsOnFire())
                        {
                            if (_fEngOnFire != null) _fEngOnFire.SetValue(e, false);
                            if (_fEngFireAmount != null) _fEngFireAmount.SetValue(e, 0f);
                            if (_fEngFireInstance != null) _fEngFireInstance.SetValue(e, null);
                        }
                    }
                    catch { }
                    return;
                }

                // ignite: replicate Engine.DamageUpdate's ignition block deterministically
                bool destroyed = false;
                try { destroyed = e.IsDestroyed(); } catch { }
                if (destroyed) return;

                if (_fEngOnFire == null || _fEngFireFX == null || _fEngFireInstance == null || _fEngFireAmount == null)
                {
                    // reflections unavailable: fall back to the game's own (random) path
                    for (int k = 0; k < 24 && !e.IsOnFire() && !e.IsDestroyed(); k++) e.Damage(1f, true);
                    return;
                }

                GameObject prefab = _fEngFireFX.GetValue(e) as GameObject;
                if (prefab == null) return;
                GameObject fx = UnityEngine.Object.Instantiate(prefab);
                fx.transform.parent = e.transform;
                fx.transform.localScale = Vector3.one;
                fx.transform.localPosition = Vector3.zero;
                fx.transform.localEulerAngles = Vector3.zero;
                _fEngFireInstance.SetValue(e, fx);
                _fEngOnFire.SetValue(e, true);
                _fEngFireAmount.SetValue(e, Mathf.Clamp(amount >= 0f ? amount : 0.1f, 0.1f, 1f));
                try
                {
                    int layer = 0;
                    var mesh = _fEngMesh != null ? _fEngMesh.GetValue(e) as GameObject : null;
                    if (mesh != null) layer = mesh.layer;
                    SetLayerRecursively(fx, layer);
                }
                catch { }
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // v1.3.2: fuselage / electrical fire areas (FireArea)
        //
        // ElectricalSystem.Update rolls a random chance every few seconds and calls
        // m_fireArea.StartFire(1); FireArea.Update then ramps the intensity, spreads
        // to neighbouring areas with a random catch roll and deals fire damage in a
        // radius. Run on both machines independently that produces different fires
        // and double fire damage. The host is now the single owner:
        //   * its 1 Hz reconciliation packet carries every FireArea's
        //     (onFire, intensity, centre);
        //   * the guest's FireArea.Update is skipped while that data flows (so no
        //     local spread / ramp / DoT there — the host's DoT reaches the guest
        //     through the hull channel) and only drives the FX scale;
        //   * guest-side random ignitions (ElectricalSystem -> FireArea.StartFire)
        //     are blocked; our own mirror call is allowed via ApplyingFire.
        // ------------------------------------------------------------------

        private static FieldInfo _fFireAreas, _fFaIntensity, _fFaCentre, _fFaScaler;
        private static bool _fireFieldsResolved;
        private static bool _applyingFire;
        public static float LastFireSyncTime = -999f;

        private static void ResolveFireFields()
        {
            if (_fireFieldsResolved) return;
            _fireFieldsResolved = true;
            try { _fFireAreas = AccessTools.Field(typeof(FireOverview), "m_allInteractiveFireAreas"); } catch { }
            try { _fFaIntensity = AccessTools.Field(typeof(FireArea), "m_fireIntensity"); } catch { }
            try { _fFaCentre = AccessTools.Field(typeof(FireArea), "m_fireCentreNumber"); } catch { }
            try { _fFaScaler = AccessTools.Field(typeof(FireArea), "m_effectScaler"); } catch { }
        }

        public static bool ApplyingFire
        {
            get { return _applyingFire; }
        }

        /// <summary>True while the host's fire-area state is being received (guest).</summary>
        public static bool HostFireSyncActiveForGuest()
        {
            try
            {
                CoopPlugin p = CoopPlugin.Local;
                return p != null && p.IsGuest && (Time.unscaledTime - LastFireSyncTime) < 3f;
            }
            catch { return false; }
        }

        /// <summary>FireAreas of the current bomber in the prefab's serialized order
        /// (identical on every machine).</summary>
        public static FireArea[] FindFireAreas()
        {
            try
            {
                GameObject bomber = CommandSync.Bomber();
                if (bomber == null) return null;
                FireOverview ov = bomber.GetComponentInChildren<FireOverview>(true);
                if (ov != null)
                {
                    ResolveFireFields();
                    if (_fFireAreas != null)
                    {
                        FireArea[] arr = _fFireAreas.GetValue(ov) as FireArea[];
                        if (arr != null && arr.Length > 0) return arr;
                    }
                }
                return bomber.GetComponentsInChildren<FireArea>(true);
            }
            catch { return null; }
        }

        private static void SetFireScale(FireArea fa, float intensity)
        {
            try
            {
                if (fa == null || _fFaScaler == null) return;
                EffectScaler sc = _fFaScaler.GetValue(fa) as EffectScaler;
                if (sc != null) sc.SetScale(Mathf.Pow(Mathf.Clamp01(intensity), 4f));
            }
            catch { }
        }

        /// <summary>Called from P_FireArea_Update while the guest skips the original
        /// Update: keeps the flame effect size in step with the mirrored intensity.</summary>
        public static void SyncFireAreaVisual(FireArea fa)
        {
            try
            {
                if (fa == null) return;
                float i = 0f;
                try { if (fa.IsOnFire()) i = fa.GetFireIntensityNormalised(); } catch { }
                SetFireScale(fa, i);
            }
            catch { }
        }

        /// <summary>Mirror one fire area to the host's state (guest).</summary>
        public static void EnsureFireArea(FireArea fa, bool onFire, float intensity, int centre)
        {
            if (fa == null) return;
            bool prev = _applyingFire;
            _applyingFire = true;
            try
            {
                ResolveFireFields();
                bool cur = false;
                try { cur = fa.IsOnFire(); } catch { }
                int c = Mathf.Clamp(centre, 0, 8);

                if (onFire && !cur)
                {
                    try { fa.StartFire(c); } catch { }
                    try
                    {
                        if (_fFaIntensity != null) _fFaIntensity.SetValue(fa, Mathf.Clamp(intensity, 0.05f, 1f));
                        if (_fFaCentre != null) _fFaCentre.SetValue(fa, c);
                    }
                    catch { }
                    SyncFireAreaVisual(fa);
                }
                else if (!onFire && cur)
                {
                    try { fa.PutOutFire(9999f); } catch { }
                    SyncFireAreaVisual(fa);
                }
                else if (onFire && cur)
                {
                    float curI = 0f;
                    try { curI = fa.GetFireIntensityNormalised(); } catch { }
                    try
                    {
                        if (_fFaIntensity != null && Mathf.Abs(curI - intensity) > 0.15f)
                            _fFaIntensity.SetValue(fa, Mathf.Clamp(intensity, 0.05f, 1f));
                        if (_fFaCentre != null)
                        {
                            object cv = _fFaCentre.GetValue(fa);
                            if (cv is int && (int)cv != c) _fFaCentre.SetValue(fa, c);
                        }
                    }
                    catch { }
                    SyncFireAreaVisual(fa);
                }
            }
            catch { }
            finally { _applyingFire = prev; }
        }

        // ------------------------------------------------------------------
        // host: periodic send
        // ------------------------------------------------------------------

        private static FieldInfo _fFuelLevel, _fLeaking;
        private static bool _fuelFieldsResolved;

        private static void ResolveFuelFields()
        {
            if (_fuelFieldsResolved) return;
            _fuelFieldsResolved = true;
            try { _fFuelLevel = AccessTools.Field(typeof(FuelTank), "m_fuelLevel"); } catch { }
            try { _fLeaking = AccessTools.Field(typeof(FuelTank), "m_isLeaking"); } catch { }
        }

        public static void HostTick(float dt)
        {
            if (!IsHost()) return;
            _timer += dt;
            if (_timer < 1f) return;
            _timer = 0f;
            Send();
        }

        public static void Send()
        {
            CoopPlugin plugin = Plugin();
            if (plugin == null || !plugin.IsHost) return;

            BomberSystems systems = null;
            try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }
            if (systems == null || CommandSync.Bomber() == null) return;

            ResolveFuelFields();
            var w = new PayloadWriter();
            w.Byte(KIND_AIRCRAFT);

            for (int i = 0; i < 2; i++)
            {
                float fuel = 0f;
                byte leak = 0;
                try
                {
                    FuelTank t = systems.GetFuelTank(i);
                    if (t != null)
                    {
                        if (_fFuelLevel != null)
                        {
                            object v = _fFuelLevel.GetValue(t);
                            if (v is float) fuel = (float)v;
                        }
                        else fuel = t.GetFuel();
                        if (_fLeaking != null)
                        {
                            object v = _fLeaking.GetValue(t);
                            leak = (v is bool && (bool)v) ? (byte)1 : (byte)0;
                        }
                        else leak = t.IsLeaking() ? (byte)1 : (byte)0;
                    }
                }
                catch { }
                w.Float(fuel);
                w.Byte(leak);
            }

            w.UShort(BuildStationLockMask(systems));

            byte num, idx;
            BuildMissileState(systems, out num, out idx);
            w.Byte(num);
            w.Byte(idx);

            // v1.3.1: engine fire state (appended — older readers simply stop here).
            // [byte engineCount][per engine: byte onFire, byte intensity 0..255]
            int engN = 0;
            try { engN = systems.GetEngineCount(); } catch { }
            engN = Mathf.Clamp(engN, 0, 8);
            w.Byte((byte)engN);
            for (int i = 0; i < engN; i++)
            {
                byte f = 0, amt = 0;
                try
                {
                    Engine e = systems.GetEngine(i);
                    if (e != null && e.IsOnFire())
                    {
                        f = 1;
                        float a = 0.1f;
                        try { a = e.GetFireIntensityNormalised(); } catch { }
                        amt = (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 1, 255);
                    }
                }
                catch { }
                w.Byte(f);
                w.Byte(amt);
            }

            // v1.3.2: fire areas (appended).
            // [byte areaCount][per area: byte onFire, byte intensity, byte centre]
            FireArea[] faList = FindFireAreas();
            int faN = faList != null ? Mathf.Min(faList.Length, 32) : 0;
            ResolveFireFields();
            w.Byte((byte)faN);
            for (int i = 0; i < faN; i++)
            {
                byte on = 0, inten = 0, cen = 0;
                try
                {
                    FireArea fa = faList[i];
                    if (fa != null && fa.IsOnFire())
                    {
                        on = 1;
                        float a = fa.GetFireIntensityNormalised();
                        inten = (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 1, 255);
                        if (_fFaCentre != null)
                        {
                            object c = _fFaCentre.GetValue(fa);
                            if (c is int) cen = (byte)Mathf.Clamp((int)c, 0, 8);
                        }
                    }
                }
                catch { }
                w.Byte(on);
                w.Byte(inten);
                w.Byte(cen);
            }

            // v1.3.4: hydraulics / oxygen / electrical broken+unreliable flags
            // (these states can start RANDOMLY via the reliability timers).
            w.Byte(ForceSync.BuildSystemFlags(systems));

            // v1.3.5: gun ammo / belt reconciliation (both machines fake-consume on
            // the peer, so the counts can drift by the firing-state lag; keep the
            // HUD numbers & belt changes aligned with the host).
            // [byte feedCount][per feed: byte infinite, int current, int belts]
            AmmoFeed[] feeds = null;
            try { feeds = systems.GetAmmoFeeds(); } catch { }
            int feedN = feeds != null ? Mathf.Min(feeds.Length, 8) : 0;
            w.Byte((byte)feedN);
            for (int i = 0; i < feedN; i++)
            {
                bool inf = false; int cur = -1; int belts = -1;
                try
                {
                    AmmoFeed af = feeds != null && i < feeds.Length ? feeds[i] : null;
                    if (af != null) ForceSync.ReadAmmo(af, out inf, out cur, out belts);
                }
                catch { }
                w.Byte(inf ? (byte)1 : (byte)0);
                w.Int(cur);
                w.Int(belts);
            }

            // v1.3.8: endless-mode score / wave counters (host authoritative so the
            // guest's HUD score matches: both machines add wave/time score locally,
            // and the time bonus depends on each machine's own wave timer).
            // Zero in standard mode / when the endless singleton is absent.
            int eWave = 0, eDone = 0, eScore = 0;
            try
            {
                EndlessModeGameFlow egf = Singleton<EndlessModeGameFlow>.Instance;
                EndlessModeGameFlow.EndlessModeResult eres = egf != null ? egf.GetEndlessModeResult() : null;
                if (eres != null)
                {
                    eWave = eres.m_waveReached;
                    eDone = eres.m_wavesActuallyCompleted;
                    eScore = eres.m_totalScore;
                }
            }
            catch { }
            w.Int(eWave);
            w.Int(eDone);
            w.Int(eScore);

            plugin.SendCommand(w.ToArray());
            Sent++;
        }

        // ------------------------------------------------------------------
        // guest: apply
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
            try
            {
                PayloadReader r = new PayloadReader(payload);
                byte kind = r.Byte();
                if (kind != KIND_AIRCRAFT) return;

                BomberSystems systems = null;
                try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }
                if (systems == null) return;

                ResolveFuelFields();
                for (int i = 0; i < 2; i++)
                {
                    float fuel = r.Float();
                    byte leak = r.Byte();
                    try
                    {
                        FuelTank t = systems.GetFuelTank(i);
                        if (t == null) continue;
                        if (_fFuelLevel != null) _fFuelLevel.SetValue(t, fuel);
                        if (_fLeaking != null) _fLeaking.SetValue(t, leak != 0);
                    }
                    catch { }
                }

                ushort lockMask = r.UShort();
                ApplyStationLockMask(systems, lockMask);

                byte num = r.Byte();
                byte idx = r.Byte();
                ApplyMissileState(systems, num, idx);

                // v1.3.1: engine fire state (absent in older senders)
                if (r.HasMore)
                {
                    int engN = r.Byte();
                    for (int i = 0; i < engN; i++)
                    {
                        bool onFire = r.Byte() != 0;
                        byte amtB = r.Byte();
                        try
                        {
                            Engine e = systems.GetEngine(i);
                            if (e != null) EnsureEngineFire(e, onFire, amtB / 255f);
                        }
                        catch { }
                    }
                }

                // v1.3.2: fire areas (absent in older senders)
                if (r.HasMore)
                {
                    FireArea[] areas = FindFireAreas();
                    ResolveFireFields();
                    int faN = r.Byte();
                    for (int i = 0; i < faN; i++)
                    {
                        bool onFire = r.Byte() != 0;
                        byte inten = r.Byte();
                        byte cen = r.Byte();
                        try
                        {
                            if (areas != null && i < areas.Length && areas[i] != null)
                                EnsureFireArea(areas[i], onFire, inten / 255f, cen);
                        }
                        catch { }
                    }
                    LastFireSyncTime = Time.unscaledTime;
                }

                // v1.3.4: system-failure flags (absent in older senders)
                if (r.HasMore)
                {
                    byte sysFlags = r.Byte();
                    ForceSync.ApplySystemFlags(systems, sysFlags);
                }

                // v1.3.5: gun ammo / belt reconciliation (absent in older senders)
                if (r.HasMore)
                {
                    int feedN = r.Byte();
                    for (int i = 0; i < feedN; i++)
                    {
                        bool inf = r.Byte() != 0;
                        int cur = r.Int();
                        int belts = r.Int();
                        try
                        {
                            AmmoFeed[] feeds = systems.GetAmmoFeeds();
                            if (feeds != null && i < feeds.Length && feeds[i] != null)
                                ForceSync.WriteAmmo(feeds[i], inf, cur, belts);
                        }
                        catch { }
                    }
                }

                // v1.3.8: endless-mode score / wave counters (absent in older senders).
                // The HUD reads GetEndlessModeResult().m_totalScore every frame
                // (EndlessModeController.Update -> EndlessModeUI.SetScore), so writing
                // the fields is enough to keep the guest's HUD score on the host's.
                if (r.HasMore)
                {
                    int eWave = r.Int();
                    int eDone = r.Int();
                    int eScore = r.Int();
                    try
                    {
                        EndlessModeGameFlow egf = Singleton<EndlessModeGameFlow>.Instance;
                        EndlessModeGameFlow.EndlessModeResult eres = egf != null ? egf.GetEndlessModeResult() : null;
                        if (eres != null)
                        {
                            if (eres.m_waveReached != eWave) eres.m_waveReached = eWave;
                            if (eres.m_wavesActuallyCompleted != eDone) eres.m_wavesActuallyCompleted = eDone;
                            if (eres.m_totalScore != eScore) eres.m_totalScore = eScore;
                        }
                        // v1.3.9: the HUD wave label follows the host too. The wave
                        // number is not stored anywhere (local coroutine index), but
                        // m_waveReached is incremented exactly where SetWave(index) is
                        // called (DoWave) -> wave shown = m_waveReached, index = -1.
                        // SetWave is idempotent (only animates on change).
                        if (eWave > 0 && eWave <= 9999)
                        {
                            EndlessModeUI ui = Singleton<EndlessModeUI>.Instance;
                            if (ui != null) ui.SetWave(eWave - 1);
                        }
                    }
                    catch { }
                }

                Applied++;
            }
            catch (Exception e)
            {
                Failures++;
                if (Failures <= 10) CoopPlugin.Log.LogWarning("Periodic aircraft sync failed: " + e.Message);
            }
        }
    }

    /// <summary>
    /// v1.3.2: the guest does not run FireArea.Update while host fire state flows:
    /// the host owns spread / intensity ramp / fire damage (its DoT reaches the
    /// guest through the hull channel). This prefix keeps the flame effect size in
    /// step and stops the guest's random local fire logic.
    /// </summary>
    [HarmonyPatch(typeof(FireArea), "Update")]
    internal static class P_FireArea_Update
    {
        static bool Prefix(FireArea __instance)
        {
            try
            {
                if (PeriodicSync.HostFireSyncActiveForGuest())
                {
                    PeriodicSync.SyncFireAreaVisual(__instance);
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    /// <summary>v1.3.2: guest-side random ignitions (ElectricalSystem -> StartFire)
    /// are not authoritative; only the host's mirrored state may light a fire.</summary>
    [HarmonyPatch(typeof(FireArea), "StartFire")]
    internal static class P_FireArea_StartFire
    {
        static bool Prefix()
        {
            try
            {
                if (PeriodicSync.ApplyingFire) return true;
                if (PeriodicSync.HostFireSyncActiveForGuest()) return false;
            }
            catch { }
            return true;
        }
    }
}
