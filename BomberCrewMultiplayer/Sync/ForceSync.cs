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
    /// v1.0.4: one-shot "force full sync" lane. The normal lanes are event/Δ
    /// driven, so anything that only changes in small steps (fuel burn, gun ammo,
    /// system reliability) or that diverged behind a guard (extinguisher, bomb
    /// racks) can stay out of step for a long time. The host therefore exposes a
    /// F8 "force sync" button that serialises the ENTIRE authoritative state in one
    /// packet and the guest applies it wholesale. This is a user-triggered safety
    /// net, not a per-frame stream.
    ///
    /// Wire (MSG_CMD, kind 49):
    ///   [byte kind=49][byte hasBomber]
    ///   [float fuel0][byte leak0][float fuel1][byte leak1]
    ///   [byte rackCount][rackCount × byte rackState]
    ///   [byte ammoFeedCount][each: byte infinite, int ammo, int belts]
    ///   [byte engineCount][each: byte destroyed, byte onFire, byte switchedOn]
    ///   [byte sysFlags][float hydHp][float oxyHp][float elecHp]
    ///   [byte extMask][byte gear][byte door][int altitudeTarget]
    ///   [int objCount][each: uint id, byte flags]
    /// </summary>
    internal static class ForceSync
    {
        public const byte KIND_FULL = 49;

        private const byte FL_LEAK0 = 1;
        private const byte FL_LEAK1 = 2;
        private const byte FL_HYD_BROKEN = 1;
        private const byte FL_HYD_UNRELIABLE = 2;
        private const byte FL_OXY_BROKEN = 4;
        private const byte FL_OXY_UNRELIABLE = 8;
        private const byte FL_ELEC_BROKEN = 16;
        private const byte FL_ELEC_UNRELIABLE = 32;

        public static int Sent;
        public static int Applied;
        public static int Failed;

        private static FieldInfo _fFuelLevel;
        private static FieldInfo _fLeaking;
        private static bool _fuelFieldsResolved;
        private static FieldInfo _fExtinguishesLeft;
        private static bool _extinguishesLeftResolved;

        // v1.3.0: gun ammo feeds. The old code restored ammo with
        // AmmoFeed.SetAmmoPerBelt(currentAmmo, true), which (a) overwrote the
        // belt SIZE (m_ammoPerBelt) with the current ammo, (b) set m_currentAmmo
        // but (c) forced m_hasAmmoFeed = true — after that ChangeBelt() refills
        // forever and GetBelts() always returns 1, and the ammo bar's denominator
        // is wrong. The private fields are set directly instead.
        private static FieldInfo _fAmmoCurrent, _fAmmoBelts, _fAmmoInfinite;
        private static bool _ammoFieldsResolved;

        private static void ResolveAmmoFields()
        {
            if (_ammoFieldsResolved) return;
            _ammoFieldsResolved = true;
            try { _fAmmoCurrent = AccessTools.Field(typeof(AmmoFeed), "m_currentAmmo"); } catch { }
            try { _fAmmoBelts = AccessTools.Field(typeof(AmmoFeed), "m_numBelts"); } catch { }
            try { _fAmmoInfinite = AccessTools.Field(typeof(AmmoFeed), "m_isInfinite"); } catch { }
        }

        /// <summary>v1.3.5: raw ammo-feed read (current belt ammo + spare belts + infinite).
        /// Shared by ForceSync and the 1 Hz PeriodicSync reconciliation.</summary>
        public static void ReadAmmo(AmmoFeed af, out bool infinite, out int current, out int belts)
        {
            infinite = false; current = -1; belts = -1;
            if (af == null) return;
            ResolveAmmoFields();
            try { infinite = af.IsInfinite(); } catch { }
            try { current = af.GetAmmo(); } catch { }
            try { belts = af.GetBelts(); } catch { }
            try
            {
                if (_fAmmoCurrent != null)
                {
                    object v = _fAmmoCurrent.GetValue(af);
                    if (v is int) current = (int)v;
                }
                if (_fAmmoBelts != null)
                {
                    object v2 = _fAmmoBelts.GetValue(af);
                    if (v2 is int) belts = (int)v2;
                }
            }
            catch { }
        }

        /// <summary>v1.3.5: raw ammo-feed write (see v1.3.0 notes — do NOT use
        /// SetAmmoPerBelt, it clobbers the belt size and the linked-feed flag).</summary>
        public static void WriteAmmo(AmmoFeed af, bool infinite, int current, int belts)
        {
            if (af == null) return;
            ResolveAmmoFields();
            try
            {
                if (_fAmmoInfinite != null) _fAmmoInfinite.SetValue(af, infinite);
                else af.SetInfinite(infinite);
                if (!infinite)
                {
                    if (_fAmmoCurrent != null && current >= 0) _fAmmoCurrent.SetValue(af, current);
                    if (_fAmmoBelts != null && belts >= 0) _fAmmoBelts.SetValue(af, belts);
                }
            }
            catch { }
        }

        private static void ResolveFuelFields()
        {
            if (_fuelFieldsResolved) return;
            _fuelFieldsResolved = true;
            try { _fFuelLevel = AccessTools.Field(typeof(FuelTank), "m_fuelLevel"); } catch { }
            try { _fLeaking = AccessTools.Field(typeof(FuelTank), "m_isLeaking"); } catch { }
        }

        private static void SetExtinguishesLeft(StationFlightEngineer eng, int value)
        {
            if (!_extinguishesLeftResolved)
            {
                _extinguishesLeftResolved = true;
                try { _fExtinguishesLeft = AccessTools.Field(typeof(StationFlightEngineer), "m_numExtinguishesLeft"); } catch { }
            }
            if (_fExtinguishesLeft != null)
            {
                try { _fExtinguishesLeft.SetValue(eng, value); } catch { }
            }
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
        // host: build a full snapshot and broadcast it
        // ------------------------------------------------------------------

        public static void SendFull()
        {
            if (!IsHost()) return;
            CoopPlugin plugin = Plugin();
            if (plugin == null) return;

            var w = new PayloadWriter();
            w.Byte(KIND_FULL);

            BomberSystems systems = null;
            try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }
            bool hasBomber = systems != null && CommandSync.Bomber() != null;
            w.Byte(hasBomber ? (byte)1 : (byte)0);

            if (hasBomber)
            {
                ResolveFuelFields();

                // --- fuel (2 tanks) ---
                FuelTank[] tanks = null;
                try { tanks = systems.GetFuelTanks(); } catch { }
                for (int i = 0; i < 2; i++)
                {
                    float fuel = -1f;
                    bool leak = false;
                    try
                    {
                        if (tanks != null && i < tanks.Length && tanks[i] != null)
                        {
                            if (_fFuelLevel != null) { object v = _fFuelLevel.GetValue(tanks[i]); if (v is float) fuel = (float)v; }
                            else fuel = tanks[i].GetFuel();
                            if (_fLeaking != null) { object v = _fLeaking.GetValue(tanks[i]); leak = v is bool && (bool)v; }
                            else leak = tanks[i].IsLeaking();
                        }
                    }
                    catch { }
                    w.Float(fuel);
                    w.Byte(leak ? (i == 0 ? FL_LEAK0 : FL_LEAK1) : (byte)0);
                }

                // --- bomb racks ---
                List<BombLoad.BombRackState> racks = null;
                try { var load = systems.GetBombLoad(); if (load != null) racks = load.GetBombRackStates(); } catch { }
                int rackN = racks != null ? Mathf.Min(racks.Count, 60) : 0;
                w.Byte((byte)rackN);
                for (int i = 0; i < rackN; i++)
                {
                    byte s = 0;
                    try { s = (byte)(int)racks[i]; } catch { }
                    w.Byte(s);
                }

                // --- gun ammo feeds ---
                // v1.3.0: send the RAW fields (current belt ammo + spare belts) so
                // the guest can restore them exactly; GetAmmo() returns 1 for
                // infinite feeds and GetBelts() returns 1 for linked feeds.
                AmmoFeed[] feeds = null;
                try { feeds = systems.GetAmmoFeeds(); } catch { }
                int feedN = feeds != null ? Mathf.Min(feeds.Length, 8) : 0;
                w.Byte((byte)feedN);
                ResolveAmmoFields();
                for (int i = 0; i < feedN; i++)
                {
                    AmmoFeed af = feeds != null && i < feeds.Length ? feeds[i] : null;
                    bool infinite = false; int ammo = -1; int belts = -1;
                    try { if (af != null) ReadAmmo(af, out infinite, out ammo, out belts); } catch { }
                    w.Byte(infinite ? (byte)1 : (byte)0);
                    w.Int(ammo);
                    w.Int(belts);
                }

                // --- engines ---
                int engineN = 0;
                try { engineN = systems.GetEngineCount(); } catch { }
                engineN = Mathf.Clamp(engineN, 0, 8);
                w.Byte((byte)engineN);
                for (int i = 0; i < engineN; i++)
                {
                    byte destroyed = 0, onFire = 0, on = 0;
                    try
                    {
                        Engine e = systems.GetEngine(i);
                        if (e != null)
                        {
                            if (e.IsDestroyed()) destroyed = 1;
                            if (e.IsOnFire()) onFire = 1;
                            if (e.IsOn()) on = 1;
                        }
                    }
                    catch { }
                    w.Byte(destroyed);
                    w.Byte(onFire);
                    w.Byte(on);
                }

                // --- system failures ---
                byte sysFlags = BuildSystemFlags(systems);
                float hydHp = -1f, oxyHp = -1f, elecHp = -1f;
                try
                {
                    var hyd = systems.GetHydraulics();
                    if (hyd != null) hydHp = hyd.GetHealthNormalised();
                }
                catch { }
                try
                {
                    var oxy = systems.GetOxygenTank();
                    if (oxy != null) oxyHp = oxy.GetHealthNormalised();
                }
                catch { }
                try
                {
                    var el = systems.GetElectricalSystem();
                    if (el != null) elecHp = el.GetHealthNormalised();
                }
                catch { }
                w.Byte(sysFlags);
                w.Float(hydHp);
                w.Float(oxyHp);
                w.Float(elecHp);

                // --- extinguishers (bitmask) ---
                byte extMask = 0;
                for (int i = 0; i < 8; i++)
                {
                    try
                    {
                        var ext = systems.GetEngineExtinguisher(i);
                        if (ext != null && ext.IsEnabled()) extMask |= (byte)(1 << i);
                    }
                    catch { }
                }
                w.Byte(extMask);

                // --- extinguisher count remaining (engineer station) ---
                int extinguishesLeft = 0;
                try
                {
                    var eng = systems.GetStationFor(BomberSystems.StationType.FlightEngineer) as StationFlightEngineer;
                    if (eng != null) extinguishesLeft = eng.GetExtinguishesLeft();
                }
                catch { }
                w.Int(extinguishesLeft);

                // --- gear / doors ---
                byte gear = 0, door = 0;
                try { gear = (byte)(int)systems.GetLandingGear().GetState(); } catch { }
                try { door = (byte)(int)systems.GetBombBayDoors().GetState(); } catch { }
                w.Byte(gear);
                w.Byte(door);

                // --- altitude target ---
                int alt = 0;
                try { alt = systems.GetBomberState().GetAltitudeTarget(); } catch { }
                w.Int(alt);
            }

            // --- objectives (host authoritative) ---
            int objCount = 0;
            try
            {
                var mgr = Singleton<ObjectiveManager>.Instance;
                var list = mgr != null ? mgr.GetCurrentObjectives() : null;
                objCount = list != null ? Mathf.Min(list.Count, 64) : 0;
            }
            catch { }
            w.Int(objCount);
            for (int i = 0; i < objCount; i++)
            {
                try
                {
                    var mgr = Singleton<ObjectiveManager>.Instance;
                    var list = mgr.GetCurrentObjectives();
                    ObjectiveManager.Objective o = list[i];
                    byte flags = 0;
                    if (o != null && o.m_complete) flags |= 1;
                    if (o != null && o.m_failed) flags |= 2;
                    w.UInt(o != null ? ObjectiveId(o) : 0);
                    w.Byte(flags);
                }
                catch { w.UInt(0); w.Byte(0); }
            }

            // v1.1.1: extra state appended AFTER the objective block (additive wire:
            // an older receiver simply ignores the trailing bytes).
            //   [ushort stationLockMask][byte fuelTransferDir]
            //   [byte missileNum][byte missileIndex][byte aborted]
            ushort lockMask = 0;
            byte transferDir = 0, mNum = 255, mIdx = 255, aborted = 0;
            try
            {
                BomberSystems systems2 = null;
                try { systems2 = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }
                lockMask = PeriodicSync.BuildStationLockMask(systems2);
                transferDir = (byte)Mathf.Clamp(ActionSync.FuelTransferDir, 0, 2);
                PeriodicSync.BuildMissileState(systems2, out mNum, out mIdx);
                try { aborted = Singleton<MissionCoordinator>.Instance.IsOutwardJourney() ? (byte)0 : (byte)1; } catch { }
            }
            catch { }
            w.UShort(lockMask);
            w.Byte(transferDir);
            w.Byte(mNum);
            w.Byte(mIdx);
            w.Byte(aborted);

            // v1.3.13: bomb-bay load config asset name (trailing; "" = null/default)
            string blName = "";
            try
            {
                BombLoadConfig blcfg = ConfigSync.CurrentBombLoadConfig();
                if (blcfg != null) blName = blcfg.name ?? "";
            }
            catch { }
            w.Str(blName);

            plugin.SendCommand(w.ToArray());
            Sent++;

            // Also push a full world snapshot (pose / velocity / flight state /
            // crew / enemies / control state) so a diverged client is fully
            // re-seated, not just the discrete state above.
            try { CoopPlugin.Local.SendState(StateSync.Build()); }
            catch { }

            CoopPlugin.Log.LogInfo("ForceSync: full snapshot sent.");
        }

        // ------------------------------------------------------------------
        // v1.3.4: shared system-failure flags (ForceSync + PeriodicSync 1 Hz)
        // ------------------------------------------------------------------

        public static byte BuildSystemFlags(BomberSystems systems)
        {
            byte flags = 0;
            if (systems == null) return 0;
            try
            {
                var hyd = systems.GetHydraulics();
                if (hyd != null)
                {
                    if (hyd.IsBroken()) flags |= FL_HYD_BROKEN;
                    if (hyd.IsUnreliable()) flags |= FL_HYD_UNRELIABLE;
                }
            }
            catch { }
            try
            {
                var oxy = systems.GetOxygenTank();
                if (oxy != null)
                {
                    if (oxy.IsBroken()) flags |= FL_OXY_BROKEN;
                    if (oxy.IsUnreliable()) flags |= FL_OXY_UNRELIABLE;
                }
            }
            catch { }
            try
            {
                var el = systems.GetElectricalSystem();
                if (el != null)
                {
                    if (el.IsBroken()) flags |= FL_ELEC_BROKEN;
                    if (el.IsUnreliable()) flags |= FL_ELEC_UNRELIABLE;
                }
            }
            catch { }
            return flags;
        }

        private static readonly Dictionary<Type, FieldInfo[]> _sysFields = new Dictionary<Type, FieldInfo[]>();

        private static FieldInfo[] SysFields(Type t)
        {
            FieldInfo[] arr;
            if (_sysFields.TryGetValue(t, out arr)) return arr;
            arr = new FieldInfo[]
            {
                AccessTools.Field(t, "m_isUnreliable"),
                AccessTools.Field(t, "m_unreliableTimer"),
            };
            _sysFields[t] = arr;
            return arr;
        }

        /// <summary>
        /// v1.3.4: make the guest's hydraulics / oxygen / electrical system match the
        /// host's broken/unreliable state. Needed because those states can start
        /// RANDOMLY (reliability timers in *.Update) and they have real effects
        /// (broken hydraulics block bomb-bay doors / gear; low oxygen + broken tank
        /// hurts the crew; broken electrics spark and start fires).
        ///   broken     -> game path: DamageGetPassthrough(9999) under ApplyingHull
        ///                 (the hull prefix would otherwise swallow it on the guest)
        ///   unreliable -> set m_isUnreliable and freeze m_unreliableTimer so the
        ///                 guest does not auto-break on its own countdown; the host's
        ///                 break arrives through the flags
        ///   repaired   -> Repair()
        /// </summary>
        public static void ApplySystemFlags(BomberSystems systems, byte flags)
        {
            if (systems == null) return;
            bool prevHull = UnitSync.ApplyingHull;
            UnitSync.ApplyingHull = true;
            try
            {
                try { ApplyOneSystem(systems.GetHydraulics(), flags, FL_HYD_BROKEN, FL_HYD_UNRELIABLE); } catch { }
                try { ApplyOneSystem(systems.GetOxygenTank(), flags, FL_OXY_BROKEN, FL_OXY_UNRELIABLE); } catch { }
                try { ApplyOneSystem(systems.GetElectricalSystem(), flags, FL_ELEC_BROKEN, FL_ELEC_UNRELIABLE); } catch { }
            }
            finally { UnitSync.ApplyingHull = prevHull; }
        }

        private static void ApplyOneSystem(SmoothDamageableRepairable target, byte flags, byte brokenBit, byte unreliableBit)
        {
            if (target == null) return;
            bool wantBroken = (flags & brokenBit) != 0;
            bool wantUnrel = !wantBroken && (flags & unreliableBit) != 0;
            bool curBroken = target.IsBroken();
            bool curUnrel = target.IsUnreliable();

            if (wantBroken)
            {
                if (!curBroken)
                {
                    if (curUnrel) { try { target.Repair(); } catch { } }
                    try { target.DamageGetPassthrough(9999f, null); } catch { }
                }
                return;
            }
            if (wantUnrel)
            {
                if (curBroken) { try { target.Repair(); } catch { } }
                try
                {
                    FieldInfo[] fs = SysFields(target.GetType());
                    if (!target.IsUnreliable() && fs[0] != null) fs[0].SetValue(target, true);
                    if (fs[1] != null) fs[1].SetValue(target, 99999f);
                }
                catch { }
                return;
            }
            if (curBroken || curUnrel) { try { target.Repair(); } catch { } }
        }

        // ------------------------------------------------------------------
        // guest: apply a full snapshot
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;

            var r = new PayloadReader(payload);
            byte kind = r.Byte();
            if (kind != KIND_FULL) return;

            bool prevApplying = ActionSync.Applying;
            ActionSync.Applying = true;
            try
            {
                bool hasBomber = r.Byte() != 0;
                if (!hasBomber) { Applied++; return; }

                BomberSystems systems = null;
                try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }
                if (systems == null) return;

                // --- fuel ---
                for (int i = 0; i < 2; i++)
                {
                    float fuel = r.Float();
                    byte leakFlag = r.Byte();
                    if (fuel < 0f) continue;
                    try
                    {
                        FuelTank tank = systems.GetFuelTank(i);
                        if (tank == null) continue;
                        ResolveFuelFields();
                        if (_fFuelLevel != null) _fFuelLevel.SetValue(tank, fuel);
                        if (_fLeaking != null) _fLeaking.SetValue(tank, (leakFlag & (i == 0 ? FL_LEAK0 : FL_LEAK1)) != 0);
                    }
                    catch { }
                }

                // --- bomb racks ---
                int rackN = r.Byte();
                if (rackN > 0)
                {
                    try
                    {
                        BombLoad load = systems.GetBombLoad();
                        var racks = load != null ? load.GetBombRackStates() : null;
                        if (racks != null)
                        {
                            for (int i = 0; i < rackN; i++)
                            {
                                byte s = r.Byte();
                                if (i >= racks.Count) continue;
                                int v = s > 2 ? 2 : s;
                                racks[i] = (BombLoad.BombRackState)v;
                            }
                        }
                        else
                        {
                            for (int i = 0; i < rackN; i++) r.Byte();
                        }
                    }
                    catch { }
                }

                // --- gun ammo ---
                // v1.3.0: restore m_isInfinite / m_currentAmmo / m_numBelts directly.
                // (Old code called SetAmmoPerBelt(currentAmmo, linked: true), which
                //  clobbered the belt size & the linked-feed flag: after a force
                //  sync the guest's belts refilled forever and GetBelts() was 1.)
                int feedN = r.Byte();
                ResolveAmmoFields();
                for (int i = 0; i < feedN; i++)
                {
                    bool infinite = r.Byte() != 0;
                    int ammo = r.Int();
                    int belts = r.Int();
                    try
                    {
                        AmmoFeed[] feeds = systems.GetAmmoFeeds();
                        if (feeds == null || i >= feeds.Length || feeds[i] == null) continue;
                        WriteAmmo(feeds[i], infinite, ammo, belts);
                    }
                    catch { }
                }

                // --- engines ---
                int engineN = r.Byte();
                for (int i = 0; i < engineN; i++)
                {
                    bool destroyed = r.Byte() != 0;
                    bool onFire = r.Byte() != 0;
                    bool on = r.Byte() != 0;
                    try
                    {
                        Engine e = systems.GetEngine(i);
                        if (e == null) continue;
                        if (on && !e.IsOn()) e.SwitchOn();
                        else if (!on && e.IsOn()) e.SwitchOff();
                        // v1.3.1: deterministic fire mirror. (Engine fire ignition is a
                        // random roll in DamageUpdate, so e.Damage(5f, true) often did
                        // NOT light the fire; and a host with no fire wasn't extinguished.)
                        PeriodicSync.EnsureEngineFire(e, onFire, 0.1f);
                    }
                    catch { }
                }

                // --- system failures ---
                byte sysFlags = r.Byte();
                float hydHp = r.Float();
                float oxyHp = r.Float();
                float elecHp = r.Float();
                ApplySystemFlags(systems, sysFlags);

                // --- extinguishers ---
                byte extMask = r.Byte();
                for (int i = 0; i < 8; i++)
                {
                    bool want = (extMask & (1 << i)) != 0;
                    try
                    {
                        var ext = systems.GetEngineExtinguisher(i);
                        if (ext != null && ext.IsEnabled() != want) ext.SetEnabled(want);
                    }
                    catch { }
                }

                // --- extinguisher count remaining (engineer station) ---
                int extinguishesLeft = r.Int();
                try
                {
                    var eng = systems.GetStationFor(BomberSystems.StationType.FlightEngineer) as StationFlightEngineer;
                    if (eng != null && eng.GetExtinguishesLeft() != extinguishesLeft)
                        SetExtinguishesLeft(eng, extinguishesLeft);
                }
                catch { }

                // --- gear / doors ---
                byte gear = r.Byte();
                byte door = r.Byte();
                try
                {
                    var g = systems.GetLandingGear();
                    int curG = (int)g.GetState();
                    if (curG != gear)
                    {
                        if (gear == (int)LandingGear.GearState.Raised) g.Raise();
                        else if (gear == (int)LandingGear.GearState.Lowered) g.Lower();
                        else if (gear == (int)LandingGear.GearState.Disabled) g.Disable();
                    }
                }
                catch { }
                try
                {
                    var d = systems.GetBombBayDoors();
                    int curD = (int)d.GetState();
                    if (curD != door)
                    {
                        if (door == (int)BombBayDoors.DoorState.Open) d.Open();
                        else if (door == (int)BombBayDoors.DoorState.Closed) d.Close();
                        else if (door == (int)BombBayDoors.DoorState.Removed) d.RemoveDoors();
                    }
                }
                catch { }

                // --- altitude target ---
                int alt = r.Int();
                try { systems.GetBomberState().SetAltitudeTarget(alt); } catch { }

                // --- objectives (the host writes them after the altitude target) ---
                try
                {
                    if (r.HasMore)
                    {
                        int objCount = r.Int();
                        var mgr = Singleton<ObjectiveManager>.Instance;
                        var list = mgr != null ? mgr.GetCurrentObjectives() : null;
                        for (int i = 0; i < objCount; i++)
                        {
                            uint id = r.UInt();
                            byte flags = r.Byte();
                            if (list == null) continue;
                            bool complete = (flags & 1) != 0;
                            bool failed = (flags & 2) != 0;
                            ObjectiveManager.Objective hit = null;
                            for (int k = 0; k < list.Count; k++)
                            {
                                ObjectiveManager.Objective o = list[k];
                                if (o != null && ObjectiveId(o) == id) { hit = o; break; }
                            }
                            if (hit == null) continue;
                            try
                            {
                                if (failed && !hit.m_failed) mgr.FailObjective(hit);
                                else if (complete && !hit.m_complete)
                                {
                                    for (int guard = 0; guard < 16 && !hit.m_complete && !hit.m_failed; guard++)
                                        mgr.CompleteObjective(hit);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                // --- v1.1.1 extra state (absent in older senders) ---
                try
                {
                    if (r.HasMore)
                    {
                        ushort lockMask = r.UShort();
                        byte transferDir = r.Byte();
                        byte mNum = r.Byte();
                        byte mIdx = r.Byte();
                        byte aborted = r.Byte();

                        PeriodicSync.ApplyStationLockMask(systems, lockMask);
                        ActionSync.ApplyFuelTransferState(transferDir);
                        PeriodicSync.ApplyMissileState(systems, mNum, mIdx);
                        try
                        {
                            var mc = Singleton<MissionCoordinator>.Instance;
                            if (mc != null)
                            {
                                bool wantAbort = aborted != 0;
                                bool curOutward = mc.IsOutwardJourney();
                                if (curOutward == wantAbort) mc.SetAbort(wantAbort);
                            }
                        }
                        catch { }

                        // v1.3.13: bomb-bay load config name (trailing; absent in older senders)
                        if (r.HasMore)
                        {
                            try
                            {
                                string blName = r.Str();
                                BombLoadConfig wantBl = string.IsNullOrEmpty(blName) ? null : ConfigSync.FindBombLoadConfig(blName);
                                bool okName = string.IsNullOrEmpty(blName) || wantBl != null;
                                BombLoadConfig curBl = ConfigSync.CurrentBombLoadConfig();
                                if (okName && curBl != wantBl)
                                {
                                    BombBay bay = null;
                                    try { bay = Singleton<BomberSpawn>.Instance.GetBomberSystems().GetBombBay(); } catch { }
                                    if (bay != null) bay.SetBombLoadType(wantBl);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                Applied++;
            }
            catch (Exception e)
            {
                Failed++;
                if (Failed <= 10) CoopPlugin.Log.LogWarning("ForceSync apply: " + e.Message);
            }
            finally
            {
                ActionSync.Applying = prevApplying;
            }
        }

        private static uint ObjectiveId(ObjectiveManager.Objective o)
        {
            string key = (o.m_objectiveTitle ?? "") + "|" + (o.m_objectiveGroup ?? "");
            uint h = 2166136261u;
            for (int i = 0; i < key.Length; i++) { h ^= key[i]; h *= 16777619u; }
            return h;
        }
    }
}
