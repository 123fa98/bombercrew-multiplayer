using System;
using System.Collections.Generic;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// Semantic action commands for the deterministic station controls that the raw
    /// click router cannot reach: those buttons live in the ContextControl UI panel,
    /// outside the bomber hierarchy, so click replay never sees them. Instead of
    /// forwarding the button, we capture the game method the button actually calls and
    /// replay that same method on the peer. This keeps both simulations in lockstep
    /// without reimplementing the skill/cooldown logic.
    ///
    /// Kind bytes are appended after the shared MSG_CMD routing byte (see
    /// CommandSync.Apply). KIND_CLICK == 1 remains the legacy click command.
    /// </summary>
    internal static class ActionSync
    {
        public const byte KIND_ALTITUDE = 2;      // payload: int targetIndex
        public const byte KIND_GEAR = 3;          // payload: byte 0=lower, 1=raise
        public const byte KIND_DOORS = 4;         // payload: byte 0=close, 1=open
        public const byte KIND_FUELMIX = 5;       // payload: byte 1=correct, 2=rich
        public const byte KIND_BAILOUT = 6;       // payload: byte 0/1
        public const byte KIND_TAKEOFF = 7;       // no payload
        public const byte KIND_DROP_BOMBS = 8;    // no payload
        public const byte KIND_ARM_BOMB = 9;      // payload: int rackIndex
        public const byte KIND_EXTINGUISHER = 10; // payload: int engineIndex
        public const byte KIND_BOOST = 11;        // payload: byte 0=lean, 1=rich
        public const byte KIND_EMERGENCY_LAND = 12; // payload: byte 0=cancel, 1=start
        public const byte KIND_ABORT = 13;        // payload: byte 0/1
        public const byte KIND_SPEED = 14;        // payload: byte 0=1x, 1=3x
        public const byte KIND_SLOWDOWN = 34;     // payload: byte 0=end, 1=start (Ctrl slow-motion)
        public const byte KIND_NAV_MARK = 20;     // payload: float x3 (custom navigation direction)
        public const byte KIND_NAV_CLEAR = 21;    // no payload
        public const byte KIND_GUNNER_FOCUS = 22; // payload: byte stationIndex
        public const byte KIND_GUNNER_DEFENSIVE = 23; // payload: byte stationIndex
        public const byte KIND_GUNNER_TESTFIRE = 24;  // payload: byte stationIndex
        public const byte KIND_GUNNER_AMMO = 25;      // payload: byte stationIndex, byte type
        public const byte KIND_GUNNER_MISSILE = 26;   // payload: byte stationIndex
        public const byte KIND_RADIO_INTEL = 27;      // no payload
        public const byte KIND_RADIO_AUTOTAG = 28;    // no payload
        public const byte KIND_RADIO_SPITFIRES = 29;  // no payload
        public const byte KIND_CORKSCREW = 30;        // payload: float rechargeSeconds
        public const byte KIND_EMERGENCY_DIVE = 31;   // payload: byte superFlag, float rechargeSeconds
        public const byte KIND_FLAK_EVADE = 32;       // payload: float duration, float rechargeSeconds
        public const byte KIND_PHOTO = 33;            // no payload (uses local bomb aimer)

        /// <summary>True while a remote action is being applied (suppresses re-capture).</summary>
        public static bool Applying;

        /// <summary>
        /// True while a remote *click* is being replayed. Geometry-dependent handlers
        /// (navigator course marker) must skip their body in that case.
        /// </summary>
        public static bool ReplayingClick;

        /// <summary>Is this command byte one of ours?</summary>
        public static bool IsKind(byte kind)
        {
            return (kind >= KIND_ALTITUDE && kind <= KIND_SPEED)
                || (kind >= KIND_NAV_MARK && kind <= KIND_PHOTO)
                || kind == KIND_SLOWDOWN;
        }

        public static int Sent;
        public static int Applied;
        public static int Failed;

        // Actions received before the bomber has spawned are queued here and replayed
        // once the bomber exists (fixes "takeoff/drop not syncing" when the guest
        // receives the command mid-scene-transition).
        private static readonly List<byte[]> _pending = new List<byte[]>();

        /// <summary>Replay any queued actions that were waiting for the bomber to spawn.</summary>
        public static void ReplayPending()
        {
            try
            {
                if (_pending.Count == 0) return;
                if (CommandSync.Bomber() == null) return;

                var copy = new List<byte[]>(_pending);
                _pending.Clear();
                for (int i = 0; i < copy.Count; i++)
                    Apply(copy[i]);
            }
            catch { }
        }

        /// <summary>The navigator station of the local bomber (custom course marker).</summary>
        private static StationNavigator GetNavigator()
        {
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems == null) return null;
                return systems.GetStationFor(BomberSystems.StationType.Navigation) as StationNavigator;
            }
            catch { return null; }
        }

        /// <summary>
        /// Which station slot is this? The bomber has several gun turrets, so a gunner
        /// command must name the turret, not just "a gunner".
        /// </summary>
        private static byte StationIndexOf(Station station)
        {
            try
            {
                if (station == null) return 255;
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems == null) return 255;

                foreach (BomberSystems.StationType t in Enum.GetValues(typeof(BomberSystems.StationType)))
                    if (systems.GetStationFor(t) == station) return (byte)t;
            }
            catch { }
            return 255;
        }

        private static Station StationByIndex(byte index)
        {
            try
            {
                if (index == 255) return null;
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems == null) return null;
                return systems.GetStationFor((BomberSystems.StationType)index);
            }
            catch { return null; }
        }

        // Slow-motion (Ctrl) internals, resolved once.
        private static System.Reflection.FieldInfo _fDoingSlowdown;
        private static System.Reflection.FieldInfo _fSlowdownRemaining;
        private static System.Reflection.FieldInfo _fSlowdownMax;
        private static System.Reflection.FieldInfo _fTargetSpeed;
        private static System.Reflection.FieldInfo _fCurrentSpeed;
        private static bool _slowdownFieldsResolved;

        private static void ResolveSlowdownFields()
        {
            if (_slowdownFieldsResolved) return;
            _slowdownFieldsResolved = true;
            try { _fDoingSlowdown = AccessTools.Field(typeof(MissionSpeedControls), "m_isDoingSlowdown"); } catch { }
            try { _fSlowdownRemaining = AccessTools.Field(typeof(MissionSpeedControls), "m_slowdownAmountRemaining"); } catch { }
            try { _fSlowdownMax = AccessTools.Field(typeof(MissionSpeedControls), "m_maxSlowdownTime"); } catch { }
            try { _fTargetSpeed = AccessTools.Field(typeof(MissionSpeedControls), "m_targetSpeed"); } catch { }
            try { _fCurrentSpeed = AccessTools.Field(typeof(MissionSpeedControls), "m_currentSpeed"); } catch { }
        }

        /// <summary>Expose the slow-motion state field to the Update postfix patch.</summary>
        public static void ResolveSlowdownFieldsForPatch(MissionSpeedControls sc, out System.Reflection.FieldInfo fDoing)
        {
            ResolveSlowdownFields();
            fDoing = _fDoingSlowdown;
        }

        /// <summary>
        /// Replay a slow-motion toggle on the peer. Slow-motion is a local
        /// Time.timeScale change. The receiving side does NOT hold Ctrl, so the game's
        /// Update loop would immediately cancel a mirrored m_isDoingSlowdown. We
        /// therefore drive the two speed fields directly: set target/current to 0.5
        /// (slow) or restore 1.0, so Update sees no delta and leaves timeScale alone.
        /// </summary>
        private static void ApplySlowdown(bool active)
        {
            try
            {
                ResolveSlowdownFields();
                var sc = Singleton<MissionSpeedControls>.Instance;
                if (sc == null) return;

                if (_fTargetSpeed != null) _fTargetSpeed.SetValue(sc, active ? 0.5f : 1f);
                if (_fCurrentSpeed != null) _fCurrentSpeed.SetValue(sc, active ? 0.5f : 1f);

                if (active)
                {
                    // Give it budget so the recovery logic has something to draw from.
                    if (_fSlowdownRemaining != null && _fSlowdownMax != null)
                    {
                        float max = 10f;
                        try { max = (float)_fSlowdownMax.GetValue(sc); } catch { }
                        _fSlowdownRemaining.SetValue(sc, max);
                    }
                    // Reflect it immediately; Update will not fight us because
                    // current==target now.
                    try { Time.timeScale = 0.5f; } catch { }
                }
                else
                {
                    try { Time.timeScale = 1f; } catch { }
                }
            }
            catch { }
        }

        private static StationRadioOperator GetRadio()
        {
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems == null) return null;
                return systems.GetStationFor(BomberSystems.StationType.RadioOperator) as StationRadioOperator;
            }
            catch { return null; }
        }

        // ---------------------------------------------------------------
        // send helper
        // ---------------------------------------------------------------

        private static void SendRaw(byte kind, byte[] tail)
        {
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsOnline) return;

            if (Applying) return;             // remote action being replayed

            byte[] payload = new byte[1 + tail.Length];
            payload[0] = kind;
            Buffer.BlockCopy(tail, 0, payload, 1, tail.Length);
            plugin.SendCommand(payload);
            Sent++;

            // A semantic command supersedes the click that raised it (see
            // CommandSync.ClickCapture): the click is dropped, so the peer does not
            // depend on having that UI panel instantiated.
            if (CommandSync.ClickCapture.Active) CommandSync.ClickCapture.SemanticSent++;
        }

        // ---------------------------------------------------------------
        // capture entry points (called by Harmony prefixes)
        // ---------------------------------------------------------------

        public static void CaptureAltitude(int targetIndex)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Int(targetIndex);
            SendRaw(KIND_ALTITUDE, w.ToArray());
        }

        public static void CaptureGearLower()
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(0);
            SendRaw(KIND_GEAR, w.ToArray());
        }

        public static void CaptureGearRaise()
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(1);
            SendRaw(KIND_GEAR, w.ToArray());
        }

        public static void CaptureDoorsClose()
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(0);
            SendRaw(KIND_DOORS, w.ToArray());
        }

        public static void CaptureDoorsOpen()
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(1);
            SendRaw(KIND_DOORS, w.ToArray());
        }

        public static void CaptureFuelMix(int mix)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte((byte)mix);
            SendRaw(KIND_FUELMIX, w.ToArray());
        }

        public static void CaptureBailOut(bool active)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(active ? (byte)1 : (byte)0);
            SendRaw(KIND_BAILOUT, w.ToArray());
        }

        public static void CaptureTakeOff()
        {
            if (Applying) return;
            SendRaw(KIND_TAKEOFF, new byte[0]);
        }

        public static void CaptureDropBombs()
        {
            if (Applying) return;
            SendRaw(KIND_DROP_BOMBS, new byte[0]);
        }

        public static void CaptureArmBomb(int index)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Int(index);
            SendRaw(KIND_ARM_BOMB, w.ToArray());
        }

        public static void CaptureExtinguisher(int engineIndex)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Int(engineIndex);
            SendRaw(KIND_EXTINGUISHER, w.ToArray());
        }

        public static void CaptureBoost(bool rich)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(rich ? (byte)1 : (byte)0);
            SendRaw(KIND_BOOST, w.ToArray());
        }

        public static void CaptureEmergencyLand(bool start)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(start ? (byte)1 : (byte)0);
            SendRaw(KIND_EMERGENCY_LAND, w.ToArray());
        }

        public static void CaptureAbort(bool abort)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(abort ? (byte)1 : (byte)0);
            SendRaw(KIND_ABORT, w.ToArray());
        }

        public static void CaptureSpeed(float speed)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(speed >= 2f ? (byte)1 : (byte)0);
            SendRaw(KIND_SPEED, w.ToArray());
        }

        public static void CaptureSlowdown(bool active)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(active ? (byte)1 : (byte)0);
            SendRaw(KIND_SLOWDOWN, w.ToArray());
        }

        public static void CaptureNavMark(Vector3 dir)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Float(dir.x); w.Float(dir.y); w.Float(dir.z);
            SendRaw(KIND_NAV_MARK, w.ToArray());
        }

        public static void CaptureNavClear()
        {
            if (Applying) return;
            SendRaw(KIND_NAV_CLEAR, new byte[0]);
        }

        public static void CaptureGunnerFocus(Station station)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(StationIndexOf(station));
            SendRaw(KIND_GUNNER_FOCUS, w.ToArray());
        }

        public static void CaptureGunnerDefensive(Station station)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(StationIndexOf(station));
            SendRaw(KIND_GUNNER_DEFENSIVE, w.ToArray());
        }

        public static void CaptureGunnerTestFire(Station station)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(StationIndexOf(station));
            SendRaw(KIND_GUNNER_TESTFIRE, w.ToArray());
        }

        public static void CaptureGunnerAmmo(Station station, byte ammoType)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(StationIndexOf(station));
            w.Byte(ammoType);
            SendRaw(KIND_GUNNER_AMMO, w.ToArray());
        }

        public static void CaptureGunnerMissile(Station station)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(StationIndexOf(station));
            SendRaw(KIND_GUNNER_MISSILE, w.ToArray());
        }

        public static void CaptureRadio(byte kind)
        {
            if (Applying) return;
            SendRaw(kind, new byte[0]);
        }

        public static void CaptureCorkscrew(float recharge)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Float(recharge);
            SendRaw(KIND_CORKSCREW, w.ToArray());
        }

        public static void CaptureEmergencyDive(bool super, float recharge)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Byte(super ? (byte)1 : (byte)0);
            w.Float(recharge);
            SendRaw(KIND_EMERGENCY_DIVE, w.ToArray());
        }

        public static void CapturePhoto()
        {
            if (Applying) return;
            SendRaw(KIND_PHOTO, new byte[0]);
        }

        public static void CaptureFlakEvade(float duration, float recharge)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Float(duration);
            w.Float(recharge);
            SendRaw(KIND_FLAK_EVADE, w.ToArray());
        }

        // ---------------------------------------------------------------
        // replay (peer's command arrived)
        // ---------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 1) return;
            byte kind = payload[0];
            // Strip the kind byte and hand the rest to the kind-specific decoder.
            byte[] body = new byte[payload.Length - 1];
            Buffer.BlockCopy(payload, 1, body, 0, body.Length);
            PayloadReader r = new PayloadReader(body);

            Applying = true;
            try
            {
                BomberSystems systems = null;
                try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }

                // Bomber not spawned yet (mid-transition): queue for replay instead of
                // silently dropping the action (this is the "takeoff didn't sync" bug).
                if (systems == null)
                {
                    _pending.Add(payload);
                    if (_pending.Count > 64) _pending.RemoveAt(0);
                    return;
                }

                switch (kind)
                {
                    case KIND_ALTITUDE:
                        {
                            int idx = r.Int();
                            if (systems != null) systems.GetBomberState().SetAltitudeTarget(idx);
                            break;
                        }
                    case KIND_GEAR:
                        {
                            bool raise = r.Byte() != 0;
                            if (systems != null)
                            {
                                if (raise)
                                {
                                    // Retracting on the ground drags the fuselage along
                                    // the runway and destroys the aircraft, so a remote
                                    // raise is ignored until this plane is airborne.
                                    bool airborne = false;
                                    try
                                    {
                                        var bs = systems.GetBomberState();
                                        var phys = bs.GetPhysicsModel();
                                        airborne = phys != null && !phys.IsOnGround() && !bs.IsPreTakeOff();
                                    }
                                    catch { }
                                    if (airborne) systems.GetLandingGear().Raise();
                                }
                                else
                                {
                                    systems.GetLandingGear().Lower();
                                }
                            }
                            break;
                        }
                    case KIND_DOORS:
                        {
                            bool open = r.Byte() != 0;
                            if (systems != null)
                            {
                                if (open) systems.GetBombBayDoors().Open();
                                else systems.GetBombBayDoors().Close();
                            }
                            break;
                        }
                    case KIND_FUELMIX:
                        {
                            int mix = r.Byte();
                            if (systems != null)
                            {
                                var st = systems.GetStationFor(BomberSystems.StationType.FlightEngineer) as StationFlightEngineer;
                                if (st != null)
                                {
                                    if (mix == 2) st.SetFuelMixRich();
                                    else st.SetFuelMixCorrect();
                                }
                            }
                            break;
                        }
                    case KIND_BAILOUT:
                        {
                            bool active = r.Byte() != 0;
                            if (systems != null) systems.GetBomberState().SetBailOutOrderActive(active);
                            break;
                        }
                    case KIND_TAKEOFF:
                        if (systems != null) systems.GetBomberState().TakeOff();
                        break;
                    case KIND_DROP_BOMBS:
                        if (systems != null)
                        {
                            // The release coroutine skips every rack that is not
                            // armed. A peer that never touched the bomb panel would
                            // therefore drop nothing at all - arm everything first so
                            // the same bombs leave the bay on both screens.
                            var load = systems.GetBombLoad();
                            try
                            {
                                if (load.GetNumBombsRacksArmed() == 0) load.ArmEnoughFor(999999);
                            }
                            catch { }
                            load.DropBombs();
                        }
                        break;
                    case KIND_ARM_BOMB:
                        {
                            int idx = r.Int();
                            if (systems != null) systems.GetBombLoad().ToggleArm(idx);
                            break;
                        }
                    case KIND_EXTINGUISHER:
                        {
                            int idx = r.Int();
                            if (systems != null)
                            {
                                var ext = systems.GetEngineExtinguisher(idx);
                                if (ext != null) ext.SetEnabled(true);
                            }
                            break;
                        }
                    case KIND_BOOST:
                        {
                            bool rich = r.Byte() != 0;
                            if (systems != null)
                            {
                                var st = systems.GetStationFor(BomberSystems.StationType.FlightEngineer) as StationFlightEngineer;
                                if (st != null)
                                {
                                    if (rich) st.DoRichBoost();
                                    else st.DoLeanBoost();
                                }
                            }
                            break;
                        }
                    case KIND_EMERGENCY_LAND:
                        {
                            bool start = r.Byte() != 0;
                            if (systems != null)
                            {
                                if (start) systems.GetBomberState().EmergencyLand();
                                else systems.GetBomberState().CancelEmergencyLand();
                            }
                            break;
                        }
                    case KIND_ABORT:
                        {
                            bool abort = r.Byte() != 0;
                            try { Singleton<MissionCoordinator>.Instance.SetAbort(abort); } catch { }
                            break;
                        }
                    case KIND_SPEED:
                        {
                            bool fast = r.Byte() != 0;
                            try
                            {
                                var sc = Singleton<MissionSpeedControls>.Instance;
                                if (sc != null) sc.SetSpeed(fast ? 3f : 1f);
                            }
                            catch { }
                            break;
                        }
                    case KIND_SLOWDOWN:
                        {
                            bool active = r.Byte() != 0;
                            ApplySlowdown(active);
                            break;
                        }
                    case KIND_NAV_MARK:
                        {
                            Vector3 dir = new Vector3(r.Float(), r.Float(), r.Float());
                            var nav = GetNavigator();
                            if (nav != null) nav.SetCustomNavigationPoint(dir);
                            break;
                        }
                    case KIND_NAV_CLEAR:
                        {
                            var nav = GetNavigator();
                            if (nav != null) nav.ClearCustomNavigationPoint();
                            break;
                        }
                    case KIND_GUNNER_FOCUS:
                        {
                            var g = StationByIndex(r.Byte()) as StationGunner;
                            if (g != null) g.Focus();
                            break;
                        }
                    case KIND_GUNNER_DEFENSIVE:
                        {
                            var g = StationByIndex(r.Byte()) as StationGunner;
                            if (g != null) g.DefensiveFire();
                            break;
                        }
                    case KIND_GUNNER_TESTFIRE:
                        {
                            var g = StationByIndex(r.Byte()) as StationGunner;
                            if (g != null) g.RequestTestFire();
                            break;
                        }
                    case KIND_GUNNER_AMMO:
                        {
                            var g = StationByIndex(r.Byte()) as StationGunner;
                            byte ammo = r.Byte();
                            if (g != null)
                            {
                                if (ammo == 0) g.RequestIncendiaryAmmo();
                                else if (ammo == 1) g.RequestAPAmmo();
                                else g.RequestHEAmmo();
                            }
                            break;
                        }
                    case KIND_GUNNER_MISSILE:
                        {
                            var g = StationByIndex(r.Byte()) as StationGunner;
                            if (g != null) g.FireMissile();
                            break;
                        }
                    case KIND_RADIO_INTEL:
                        {
                            var radio = GetRadio();
                            if (radio != null) radio.GetIntel();
                            break;
                        }
                    case KIND_RADIO_AUTOTAG:
                        {
                            var radio = GetRadio();
                            if (radio != null) radio.AutoTag();
                            break;
                        }
                    case KIND_RADIO_SPITFIRES:
                        {
                            var radio = GetRadio();
                            if (radio != null) radio.DoSpitfires();
                            break;
                        }
                    case KIND_CORKSCREW:
                        {
                            float recharge = r.Float();
                            if (systems != null) systems.GetBomberState().DoCorkscrew(recharge);
                            break;
                        }
                    case KIND_EMERGENCY_DIVE:
                        {
                            bool super = r.Byte() != 0;
                            float recharge = r.Float();
                            if (systems != null) systems.GetBomberState().EmergencyDive(super, recharge);
                            break;
                        }
                    case KIND_PHOTO:
                        {
                            var st = systems.GetStationFor(BomberSystems.StationType.BombAimer);
                            var pc = systems.GetPhotoCamera();
                            var shooter = st != null ? st.GetCurrentCrewman() : null;
                            if (pc != null && shooter != null) pc.TakePhoto(shooter);
                            break;
                        }
                    case KIND_FLAK_EVADE:
                        {
                            float duration = r.Float();
                            float recharge = r.Float();
                            if (systems != null) systems.GetBomberState().DoEvadeFlak(duration, recharge);
                            break;
                        }
                    default:
                        Failed++;
                        return;
                }

                Applied++;
            }
            catch (Exception e)
            {
                Failed++;
                if (Failed <= 10) CoopPlugin.Log.LogWarning("Remote action failed: " + e.Message);
            }
            finally
            {
                Applying = false;
            }
        }
    }

    // ------------------------------------------------------------------
    // Capture prefixes: fire only for genuine local player actions.
    // ------------------------------------------------------------------

    [HarmonyPatch(typeof(BomberState), "SetAltitudeTarget")]
    internal static class P_SetAltitudeTarget
    {
        static void Prefix(int targetIndex)
        {
            try { ActionSync.CaptureAltitude(targetIndex); }
            catch (Exception e) { CoopPlugin.Log.LogWarning("altitude capture: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(LandingGear), "Lower")]
    internal static class P_LandingGear_Lower
    {
        static void Prefix() { try { ActionSync.CaptureGearLower(); } catch { } }
    }

    [HarmonyPatch(typeof(LandingGear), "Raise")]
    internal static class P_LandingGear_Raise
    {
        static void Prefix() { try { ActionSync.CaptureGearRaise(); } catch { } }
    }

    [HarmonyPatch(typeof(BombBayDoors), "Open")]
    internal static class P_BombBayDoors_Open
    {
        static void Prefix() { try { ActionSync.CaptureDoorsOpen(); } catch { } }
    }

    [HarmonyPatch(typeof(BombBayDoors), "Close")]
    internal static class P_BombBayDoors_Close
    {
        static void Prefix() { try { ActionSync.CaptureDoorsClose(); } catch { } }
    }

    [HarmonyPatch(typeof(StationFlightEngineer), "SetFuelMixRich")]
    internal static class P_FuelMixRich
    {
        static void Prefix() { try { ActionSync.CaptureFuelMix(2); } catch { } }
    }

    [HarmonyPatch(typeof(StationFlightEngineer), "SetFuelMixCorrect")]
    internal static class P_FuelMixCorrect
    {
        static void Prefix() { try { ActionSync.CaptureFuelMix(1); } catch { } }
    }

    [HarmonyPatch(typeof(BomberState), "SetBailOutOrderActive")]
    internal static class P_BailOutOrder
    {
        static void Prefix(bool active) { try { ActionSync.CaptureBailOut(active); } catch { } }
    }

    [HarmonyPatch(typeof(BomberState), "TakeOff")]
    internal static class P_TakeOff
    {
        static void Prefix() { try { ActionSync.CaptureTakeOff(); } catch { } }
    }

    [HarmonyPatch(typeof(BombLoad), "DropBombs")]
    internal static class P_DropBombs
    {
        static void Prefix() { try { ActionSync.CaptureDropBombs(); } catch { } }
    }

    [HarmonyPatch(typeof(BombLoad), "ToggleArm")]
    internal static class P_ToggleArm
    {
        static void Prefix(int index) { try { ActionSync.CaptureArmBomb(index); } catch { } }
    }

    [HarmonyPatch(typeof(EngineExtinguisher), "SetEnabled")]
    internal static class P_Extinguisher
    {
        static void Prefix(EngineExtinguisher __instance, bool enabled)
        {
            if (!enabled) return; // only activation is a meaningful player action
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems == null) return;
                for (int i = 0; i < 4; i++)
                {
                    if (systems.GetEngineExtinguisher(i) == __instance)
                    {
                        ActionSync.CaptureExtinguisher(i);
                        break;
                    }
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(StationFlightEngineer), "DoRichBoost")]
    internal static class P_RichBoost
    {
        static void Prefix() { try { ActionSync.CaptureBoost(true); } catch { } }
    }

    [HarmonyPatch(typeof(StationFlightEngineer), "DoLeanBoost")]
    internal static class P_LeanBoost
    {
        static void Prefix() { try { ActionSync.CaptureBoost(false); } catch { } }
    }

    [HarmonyPatch(typeof(BomberState), "EmergencyLand")]
    internal static class P_EmergencyLand
    {
        static void Prefix() { try { ActionSync.CaptureEmergencyLand(true); } catch { } }
    }

    [HarmonyPatch(typeof(BomberState), "CancelEmergencyLand")]
    internal static class P_CancelEmergencyLand
    {
        static void Prefix() { try { ActionSync.CaptureEmergencyLand(false); } catch { } }
    }

    [HarmonyPatch(typeof(MissionCoordinator), "SetAbort")]
    internal static class P_SetAbort
    {
        static void Prefix(bool abort) { try { ActionSync.CaptureAbort(abort); } catch { } }
    }

    [HarmonyPatch(typeof(MissionSpeedControls), "ToggleFFwd")]
    internal static class P_MissionSpeed
    {
        // The target speed after toggling is 3x unless it was already 3x (then 1x).
        // We read the private field via traversal to avoid reimplementing the toggle.
        static void Prefix(MissionSpeedControls __instance)
        {
            try
            {
                var f = AccessTools.Field(typeof(MissionSpeedControls), "m_targetSpeed");
                if (f == null) return;
                float target = (float)f.GetValue(__instance);
                ActionSync.CaptureSpeed(target >= 2f ? 1f : 3f);
            }
            catch { }
        }
    }

    /// <summary>
    /// Slow-motion (hold Ctrl) is a local Time.timeScale change. Capture the
    /// state flip so the peer enters/exits slow-motion together with the sender,
    /// otherwise the two simulations run at different rates and the aircraft drift.
    /// </summary>
    [HarmonyPatch(typeof(MissionSpeedControls), "Update")]
    internal static class P_MissionSpeed_Slowdown
    {
        private static bool _last;
        private static bool _inited;

        static void Postfix(MissionSpeedControls __instance)
        {
            try
            {
                ActionSync.ResolveSlowdownFieldsForPatch(__instance, out var fDoing);
                if (fDoing == null) return;

                bool active = (bool)fDoing.GetValue(__instance);
                if (!_inited)
                {
                    _inited = true;
                    _last = active;
                    return;
                }
                if (active == _last) return;
                _last = active;
                ActionSync.CaptureSlowdown(active);
            }
            catch { }
        }
    }

    /// <summary>
    /// Navigator "set custom course" reads the real mouse position to build a direction,
    /// so a replayed UI click on the peer would compute garbage. The direction itself is
    /// replicated instead; the body is skipped when the call comes from a click replay.
    /// </summary>
    [HarmonyPatch(typeof(StationNavigator), "SetCustomNavigationPoint")]
    internal static class P_NavMark
    {
        static bool Prefix(Vector3 inDirection)
        {
            try
            {
                if (ActionSync.ReplayingClick) return false;   // bogus direction from replay
                ActionSync.CaptureNavMark(inDirection);
            }
            catch { }
            return true;
        }
    }

    [HarmonyPatch(typeof(StationNavigator), "ClearCustomNavigationPoint")]
    internal static class P_NavClear
    {
        static bool Prefix()
        {
            try
            {
                if (ActionSync.ReplayingClick) return false;
                ActionSync.CaptureNavClear();
            }
            catch { }
            return true;
        }
    }

    // --- gunner station: attack orders, ammo, missile -------------------
    [HarmonyPatch(typeof(StationGunner), "Focus")]
    internal static class P_GunnerFocus
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerFocus(__instance); } catch { } }
    }

    [HarmonyPatch(typeof(StationGunner), "DefensiveFire")]
    internal static class P_GunnerDefensive
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerDefensive(__instance); } catch { } }
    }

    [HarmonyPatch(typeof(StationGunner), "RequestTestFire")]
    internal static class P_GunnerTestFire
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerTestFire(__instance); } catch { } }
    }

    [HarmonyPatch(typeof(StationGunner), "RequestIncendiaryAmmo")]
    internal static class P_GunnerAmmoInc
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerAmmo(__instance, 0); } catch { } }
    }

    [HarmonyPatch(typeof(StationGunner), "RequestAPAmmo")]
    internal static class P_GunnerAmmoAP
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerAmmo(__instance, 1); } catch { } }
    }

    [HarmonyPatch(typeof(StationGunner), "RequestHEAmmo")]
    internal static class P_GunnerAmmoHE
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerAmmo(__instance, 2); } catch { } }
    }

    [HarmonyPatch(typeof(StationGunner), "FireMissile")]
    internal static class P_GunnerMissile
    {
        static void Prefix(StationGunner __instance) { try { ActionSync.CaptureGunnerMissile(__instance); } catch { } }
    }

    // --- radio operator -------------------------------------------------
    [HarmonyPatch(typeof(StationRadioOperator), "GetIntel")]
    internal static class P_RadioIntel
    {
        static void Prefix() { try { ActionSync.CaptureRadio(ActionSync.KIND_RADIO_INTEL); } catch { } }
    }

    [HarmonyPatch(typeof(StationRadioOperator), "AutoTag")]
    internal static class P_RadioAutoTag
    {
        static void Prefix() { try { ActionSync.CaptureRadio(ActionSync.KIND_RADIO_AUTOTAG); } catch { } }
    }

    [HarmonyPatch(typeof(StationRadioOperator), "DoSpitfires")]
    internal static class P_RadioSpitfires
    {
        static void Prefix() { try { ActionSync.CaptureRadio(ActionSync.KIND_RADIO_SPITFIRES); } catch { } }
    }

    // --- pilot manoeuvres (arguments are plain floats, so fully replicable) ---
    [HarmonyPatch(typeof(BomberState), "DoCorkscrew")]
    internal static class P_Corkscrew
    {
        static void Prefix(float rechargeTime) { try { ActionSync.CaptureCorkscrew(rechargeTime); } catch { } }
    }

    [HarmonyPatch(typeof(BomberState), "EmergencyDive")]
    internal static class P_EmergencyDive
    {
        static void Prefix(bool superEmergencyDive, float rechargeTime)
        {
            try { ActionSync.CaptureEmergencyDive(superEmergencyDive, rechargeTime); } catch { }
        }
    }

    [HarmonyPatch(typeof(PhotoCamera), "TakePhoto")]
    internal static class P_TakePhoto
    {
        static void Prefix() { try { ActionSync.CapturePhoto(); } catch { } }
    }

    [HarmonyPatch(typeof(BomberState), "DoEvadeFlak")]
    internal static class P_FlakEvade
    {
        static void Prefix(float duration, float rechargeTime)
        {
            try { ActionSync.CaptureFlakEvade(duration, rechargeTime); } catch { }
        }
    }
}
