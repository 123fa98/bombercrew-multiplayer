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
    /// Keeps the two independent game instances looking at the same battle.
    /// The host is authoritative: it publishes the bomber pose, the enemy
    /// positions/kills, the bomber control state (altitude target, bail-out order,
    /// landing gear, bomb bay doors) and the crew's life state. The guest eases its
    /// own simulation onto that data.
    ///
    /// VERSION 4 fixes the "aircraft explodes right after take-off" bug:
    ///
    /// 1. The bomber pose is NEVER written while either side is touching the
    ///    ground. Teleporting a grounded collider makes the physics model report
    ///    a ground collision whose damage scales with velocity, which killed the
    ///    aircraft instantly (BomberPhysicsCollisionDamage.DoDamage).
    /// 2. The force-lift (BomberState.ForceToFlying) is gone. It slammed the
    ///    velocity to 60 m/s while the wheels were still on the runway, i.e. a
    ///    60 m/s collision with the ground. The guest now starts the game's own
    ///    take-off sequence instead (BomberState.TakeOff) and lifts off normally.
    /// 3. Landing gear is only retracted once the guest is actually airborne;
    ///    retracting it on the runway drags the fuselage along the ground.
    ///
    /// VERSION 5 fixes "the plane starts shaking after take-off and disappears
    /// after a course change". BomberState's transform is NOT the aircraft:
    /// BomberFlightPhysicsModel owns the Rigidbody (m_landingMesh) and every
    /// FixedUpdate it copies that body's pose onto BomberState.transform
    /// (BomberFlightPhysicsModel.FixedUpdate -> m_baseTransform.SetPositionAndRotation).
    /// Writing the transform therefore did nothing except fight that copy once per
    /// physics step:
    ///   * position/rotation flickered 50-60 times a second (the visible shaking),
    ///   * BomberCamera integrates the bomber's yaw delta into its own orbit angle,
    ///     so the flickering yaw spun the camera away from the aircraft, which is
    ///     why the plane vanished from view after turning.
    /// The pose is now driven on the Rigidbody itself, and it is applied as a
    /// velocity/angular-velocity correction instead of a teleport: the flight model
    /// keeps integrating, so corrections arrive as motion, never as a jump. Only a
    /// scene-scale desync (&gt;250 units) still snaps the body, and that path also
    /// re-seats the camera rig so the view cannot be left behind.
    /// </summary>
    internal static class StateSync
    {
        private const byte VERSION = 5;
        private const int MaxEnemies = 48;

        // Flight state bucket: 0 = on ground (PreTakeOff/Landed), 1 = Takeoff,
        // 2 = airborne (Normal/Corkscrew/EmergencyDive/EvadeFlak/landing descent).
        private static FieldInfo _flightStateField;
        private static bool _flightStateResolved;

        public static int Sent;
        public static int Applied;
        public static string LastSceneWarning = "";

        // v1.0.1: never advertise a transient loading scene. StateSync.Apply drops
        // any packet whose scene != its own, so a mid-transition name
        // (RepoolingScene / AsyncLoadGameConstants) silently discarded an otherwise
        // valid pose packet and spammed "Mission mismatch".
        private static string _lastStableScene = "";

        // v1.3.22: fighter snapshots go out every OTHER state packet (~5 Hz) to cut
        // bandwidth and per-packet enemy work when the sky fills up; the pose/control/
        // crew section still runs at the full state rate. Hot-path scratch buffers are
        // reused to avoid per-packet allocations (Mono GC churn -> frame stutter).
        private static int _fighterTick;
        private static readonly List<CrewmanAvatar> _crewScratch = new List<CrewmanAvatar>();
        private static readonly Dictionary<ushort, FighterPlane> _byKeyScratch = new Dictionary<ushort, FighterPlane>();
        private static bool[] _usedScratch = new bool[0];

        private static FieldInfo FlightStateField
        {
            get
            {
                if (!_flightStateResolved)
                {
                    _flightStateResolved = true;
                    try { _flightStateField = AccessTools.Field(typeof(BomberState), "m_currentFlightState"); }
                    catch { }
                }
                return _flightStateField;
            }
        }

        // ------------------------------------------------------------------
        // host: build a snapshot
        // ------------------------------------------------------------------

        public static byte[] Build()
        {
            var w = new PayloadWriter();
            w.Byte(VERSION);

            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }
            if (SessionSync.IsTransientScene(scene))
                scene = _lastStableScene;
            else if (!string.IsNullOrEmpty(scene))
                _lastStableScene = scene;
            w.Str(scene);

            GameObject bomber = CommandSync.Bomber();
            if (bomber == null)
            {
                w.Byte(0);
                return w.ToArray();
            }

            w.Byte(1);

            Vector3d pos = new Vector3d(bomber.transform.position);
            try
            {
                var bt = bomber.btransform();
                if (bt != null) pos = bt.position;
            }
            catch { }
            w.Double(pos.x);
            w.Double(pos.y);
            w.Double(pos.z);

            Quaternion rot = bomber.transform.rotation;
            w.Float(rot.x); w.Float(rot.y); w.Float(rot.z); w.Float(rot.w);

            BomberSystems systems = null;
            try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }

            // ---- velocity (the guest needs it, see VERSION 5 above) ----
            Vector3 velocity = Vector3.zero;
            if (systems != null)
            {
                try
                {
                    BomberState bs0 = systems.GetBomberState();
                    if (bs0 != null) velocity = bs0.GetVelocity();
                }
                catch { }
            }
            if (float.IsNaN(velocity.x) || float.IsNaN(velocity.y) || float.IsNaN(velocity.z)
                || velocity.sqrMagnitude > 40000f)
                velocity = Vector3.zero;
            w.Float(velocity.x); w.Float(velocity.y); w.Float(velocity.z);

            // ---- bomber control state (discrete, deterministic) ----

            int altitudeTarget = 0;
            bool bailOutOrder = false;
            byte doorState = 0;
            byte gearState = 0;
            bool emergencyLand = false;
            byte flightBucket = 0;

            if (systems != null)
            {
                try
                {
                    var bs = systems.GetBomberState();
                    altitudeTarget = bs.GetAltitudeTarget();
                    bailOutOrder = bs.IsBailOutOrderActive();
                    emergencyLand = bs.IsDoingEmergencyLand();
                }
                catch { }
                try { doorState = (byte)systems.GetBombBayDoors().GetState(); } catch { }
                try { gearState = (byte)systems.GetLandingGear().GetState(); } catch { }
                try
                {
                    var f = FlightStateField;
                    if (f != null)
                    {
                        int fs = (int)f.GetValue(systems.GetBomberState());
                        flightBucket = FlightStateBucket(fs);
                    }
                }
                catch { }
            }

            w.Int(altitudeTarget);
            w.Byte(bailOutOrder ? (byte)1 : (byte)0);
            w.Byte(emergencyLand ? (byte)1 : (byte)0);
            w.Byte(doorState);
            w.Byte(gearState);
            w.Byte(flightBucket);

            // Is the host's plane physically touching the ground? The guest must
            // not mirror a pose onto a grounded aircraft, so send it explicitly.
            bool hostOnGround = false;
            try
            {
                var physModel = systems.GetBomberState().GetPhysicsModel();
                hostOnGround = physModel != null && physModel.IsOnGround();
            }
            catch { }
            w.Byte(hostOnGround ? (byte)1 : (byte)0);

            // ---- crew life state ----
            _crewScratch.Clear();
            try
            {
                var spawner = Singleton<CrewSpawner>.Instance;
                if (spawner != null)
                {
                    foreach (var p in spawner.GetAllCrew())
                        if (p != null && p.m_spawnedAvatar != null) _crewScratch.Add(p.m_spawnedAvatar);
                }
            }
            catch { }

            w.Byte((byte)Mathf.Clamp(_crewScratch.Count, 0, 16));
            for (int i = 0; i < _crewScratch.Count; i++)
            {
                CrewmanAvatar av = _crewScratch[i];
                bool dead = false, countingDown = false, bailedOut = false;
                try
                {
                    var hs = av.GetHealthState();
                    dead = hs.IsDead();
                    countingDown = hs.IsCountingDown();
                }
                catch { }
                try { bailedOut = av.IsBailedOut(); } catch { }
                w.Byte(dead ? (byte)1 : (byte)0);
                w.Byte(countingDown ? (byte)1 : (byte)0);
                w.Byte(bailedOut ? (byte)1 : (byte)0);
            }

            // ---- fighters (with stable wing/index id) ----
            // v1.3.22: emitted every OTHER snapshot (~5 Hz). Fighters are the bulk of
            // the packet (up to 48 x 31 bytes) and don't need 10 Hz updates; the
            // off-snapshots carry a zero count so the guest keeps the last positions.
            if ((_fighterTick++ & 1) == 0)
            {
                List<FighterPlane> fighters = null;
                try { fighters = Singleton<FighterCoordinator>.Instance.GetAllFighters(); }
                catch { }

                int count = 0;
                if (fighters != null)
                    for (int i = 0; i < fighters.Count; i++)
                        if (fighters[i] != null) count++;

                if (count > MaxEnemies) count = MaxEnemies;
                w.Byte((byte)count);

                if (fighters != null)
                {
                    int written = 0;
                    for (int i = 0; i < fighters.Count && written < count; i++)
                    {
                        FighterPlane fp = fighters[i];
                        if (fp == null) continue;
                        written++;

                        ushort key = FighterKey(fp);

                        Vector3 local = bomber.transform.InverseTransformPoint(fp.transform.position);
                        Quaternion fr = fp.transform.rotation;
                        bool dead = false;
                        try { dead = fp.IsDestroyed(); } catch { }

                        w.UShort(key);
                        w.Float(local.x); w.Float(local.y); w.Float(local.z);
                        w.Float(fr.x); w.Float(fr.y); w.Float(fr.z); w.Float(fr.w);
                        w.Byte(dead ? (byte)1 : (byte)0);
                    }
                }
            }
            else
            {
                w.Byte(0);
            }

            // v1.6.0: complete host-authoritative fighter roster (stable id + type +
            // position/rotation), appended after the legacy section so older guests
            // (which stop reading here) still work and newer guests can mirror it.
            FighterSync.BuildRoster(w, bomber);

            Sent++;
            return w.ToArray();
        }

        /// <summary>Stable fighter id: wing index (16 bits) | index-in-wing (16 bits).</summary>
        // v1.3.10: guest-side record of which of this machine's fighters were matched
        // to a host fighter in the last enemy snapshot (i.e. the fighter is part of
        // the host-authoritative world). Used by CombatSync to let host-confirmed
        // fighters be settled by the host's simulation only, while "ghost" fighters
        // (guest-only waves) can still be shot down locally.
        private static readonly HashSet<int> _hostFighterIds = new HashSet<int>();

        public static bool IsHostFighter(FighterPlane fp)
        {
            try { return fp != null && (_hostFighterIds.Contains(fp.GetInstanceID()) || FighterSync.IsPuppet(fp)); }
            catch { return false; }
        }

        public static ushort FighterKey(FighterPlane fp)
        {
            try
            {
                var wings = Singleton<FighterCoordinator>.Instance.GetAllWings();
                if (wings != null)
                {
                    for (int w = 0; w < wings.Count && w < 255; w++)
                    {
                        FighterWing wing = wings[w];
                        if (wing == null) continue;
                        int idx = wing.GetMyFighterIndex(fp);
                        if (idx >= 0)
                        {
                            return (ushort)((w << 8) | (idx & 0xFF));
                        }
                    }
                }
            }
            catch { }
            return 0xFFFF; // unknown -> fall back to nearest-distance on the peer
        }

        /// <summary>Map BomberState.FlightState enum to a 3-bucket sync value.
        /// 0 = on ground (PreTakeOff/Landed), 1 = Takeoff, 2 = airborne.</summary>
        private static byte FlightStateBucket(int flightState)
        {
            // enum FlightState: PreTakeOff=0, Takeoff=1, Normal=2, Corkscrew=3,
            // EmergencyLanding=4, EmergencyDive=5, NormalLanding=6,
            // NormalLandingPaused=7, Landed=8, EvadeFlak=9.
            if (flightState == 1) return 1;                 // Takeoff
            if (flightState == 0 || flightState == 8) return 0; // PreTakeOff / Landed
            return 2;                                        // everything else = airborne
        }

        // ------------------------------------------------------------------
        // guest: apply a snapshot
        // ------------------------------------------------------------------

        public static void Apply(byte[] data)
        {
            if (data == null || data.Length < 8) return;

            PayloadReader r = new PayloadReader(data);
            byte ver = r.Byte();
            if (ver != VERSION) return;

            string scene = r.Str();
            string current = "";
            try { current = SceneManager.GetActiveScene().name; } catch { }
            CoopPlugin.MarkStep("stateApply hostScene=" + scene + " me=" + current);

            if (!string.IsNullOrEmpty(scene) && scene != current)
            {
                if (LastSceneWarning != scene)
                {
                    LastSceneWarning = scene;
                    CoopPlugin.Log.LogWarning("Mission mismatch: host is in '" + scene + "', you are in '" + current + "'");
                }
                return;
            }

            bool hasBomber = r.Byte() != 0;
            if (!hasBomber) return;

            double px = r.Double();
            double py = r.Double();
            double pz = r.Double();
            Quaternion targetRot = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
            Vector3 targetVel = new Vector3(r.Float(), r.Float(), r.Float());

            int altitudeTarget = r.Int();
            bool bailOutOrder = r.Byte() != 0;
            bool emergencyLand = r.Byte() != 0;
            byte doorState = r.Byte();
            byte gearState = r.Byte();
            byte flightBucket = r.Byte();
            bool hostOnGround = r.Byte() != 0;

            GameObject bomber = CommandSync.Bomber();
            if (bomber == null) return;

            BomberSystems systems = null;
            BomberState bomberState = null;
            try { systems = Singleton<BomberSpawn>.Instance.GetBomberSystems(); } catch { }
            if (systems != null) { try { bomberState = systems.GetBomberState(); } catch { } }

            // Flight phase first: it decides whether the plane may be touched at
            // all (never while it is rolling on the runway).
            byte guestBucket = ApplyFlightState(bomberState, flightBucket);
            bool guestAirborne = guestBucket >= 2 && !IsOnGround(bomberState);

            ApplyControlState(altitudeTarget, bailOutOrder, emergencyLand, doorState, gearState, guestAirborne);
            SetPoseTarget(px, py, pz, targetRot, targetVel, flightBucket, hostOnGround, guestAirborne);

            int crewCount = r.Byte();
            ApplyCrew(r, crewCount);

            int count = r.Byte();
            // v1.3.22: zero means "no fighters this snapshot" (sent every other packet
            // at ~5 Hz). Skip ApplyEnemies so the guest keeps the last enemy positions
            // and the host-fighter set untouched.
            if (count > 0)
            {
                // v1.6.0: once the host's roster block is being applied, the legacy
                // key/nearest soft matching must not touch the guest's fighters any
                // more - just consume its bytes.
                if (FighterSync.MirrorActive) SkipLegacyEnemies(r, count);
                else ApplyEnemies(bomber, r, count);
            }

            // v1.6.0: host-authoritative fighter roster (absent when the host is older).
            if (r.HasMore) FighterSync.ApplyRoster(bomber, r);

            Applied++;
        }

        /// <summary>v1.6.0: consume the legacy fighter entries without acting on them.</summary>
        private static void SkipLegacyEnemies(PayloadReader r, int count)
        {
            int n = Mathf.Clamp(count, 0, MaxEnemies);
            for (int i = 0; i < n; i++)
            {
                r.UShort();
                r.Float(); r.Float(); r.Float();
                r.Float(); r.Float(); r.Float(); r.Float();
                r.Byte();
            }
        }

        private static bool IsOnGround(BomberState bs)
        {
            try
            {
                var phys = bs != null ? bs.GetPhysicsModel() : null;
                return phys != null && phys.IsOnGround();
            }
            catch { return false; }
        }

        /// <summary>Current 3-bucket flight state of a bomber (0 ground / 1 takeoff / 2 air).</summary>
        private static byte CurrentBucket(BomberState bs)
        {
            try
            {
                var f = FlightStateField;
                if (bs == null || f == null) return 0;
                return FlightStateBucket((int)f.GetValue(bs));
            }
            catch { return 0; }
        }

        // ------------------------------------------------------------------
        // smoothed pose follow
        //
        // BomberState.transform is only a mirror: BomberFlightPhysicsModel owns the
        // aircraft Rigidbody and overwrites the transform from it in every
        // FixedUpdate. All corrections therefore go to the Rigidbody, and they are
        // applied as velocity / angular-velocity, not as a teleport:
        //
        //   wantVelocity = hostVelocity + clamp(error * k, maxPull)
        //
        // The local flight model keeps integrating, but it is continuously steered
        // onto the host's trajectory, so the aircraft tracks the host with a smooth
        // glide instead of a 10 Hz stutter.
        // ------------------------------------------------------------------

        private static bool _poseValid;
        private static Vector3d _posePos;
        private static Quaternion _poseRot;
        private static Vector3 _poseVel;
        private static float _poseAge;

        // Physics body cache (the Rigidbody that actually carries the aircraft).
        private static Rigidbody _body;
        private static object _bodyOwner;
        private static FieldInfo _bodyField;
        private static bool _bodyFieldResolved;

        // Camera rig cache, used only to re-seat the view after a hard snap.
        private static Transform _camRig;
        private static FieldInfo _trackingCamField;
        private static bool _camFieldResolved;

        // One-shot orbit reset: v0.6 could leave the camera spun away from the
        // aircraft (it accumulated the oscillation into its own yaw). When the
        // first airborne packet of a mission arrives, put the orbit back behind
        // the plane so the aircraft is guaranteed to be on screen.
        private static bool _pendingViewReset;
        private static FieldInfo _camYawField, _camLastYawField, _camLastBomberYawField;
        private static bool _camOrbitFieldsResolved;

        // v1.0.6: camera zoom-level detection. When the player zooms into the
        // fuselage (allowCameraScroll=false) the camera follows the bomber's yaw
        // 1:1, so any pose correction jitter is amplified into "camera spinning".
        // We pause rotation steering in that view and only keep position steering.
        private static FieldInfo _camZoomLevelsField, _camCurrentZoomField;
        private static bool _camZoomFieldsResolved;

        private static void SetPoseTarget(double x, double y, double z, Quaternion rot, Vector3 vel,
            byte hostBucket, bool hostOnGround, bool guestAirborne)
        {
            // Never touch a plane that is rolling on the ground or taking off:
            // a grounded collider that suddenly moves reports collision damage that
            // scales with velocity, which is what used to destroy the aircraft.
            bool allowed = hostBucket >= 2 && !hostOnGround && guestAirborne;

            if (!allowed)
            {
                _poseValid = false;
                return;
            }

            float len = Mathf.Sqrt(rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w);
            if (len < 0.1f) return;                 // corrupt rotation on the wire
            if (Math.Abs(len - 1f) > 0.01f)
                rot = new Quaternion(rot.x / len, rot.y / len, rot.z / len, rot.w / len);

            if (!_poseValid) _pendingViewReset = true;

            _posePos = new Vector3d(x, y, z);
            _poseRot = rot;
            _poseVel = vel;
            _poseAge = 0f;
            _poseValid = true;
        }

        /// <summary>
        /// The Rigidbody that actually carries the aircraft. It is a standalone
        /// object (BomberFlightPhysicsModel detaches it in Awake), so it can differ
        /// from BomberState.transform — the old code wrote the wrong one.
        /// </summary>
        private static Rigidbody PhysicsBody(BomberFlightPhysicsModel phys)
        {
            if (phys == null) return null;

            if (_body != null && ReferenceEquals(_bodyOwner, phys)) return _body;

            _body = null;
            _bodyOwner = phys;
            try
            {
                if (!_bodyFieldResolved)
                {
                    _bodyFieldResolved = true;
                    _bodyField = AccessTools.Field(typeof(BomberFlightPhysicsModel), "m_landingMesh");
                }
                if (_bodyField != null) _body = _bodyField.GetValue(phys) as Rigidbody;
                if (_body == null) _body = phys.GetComponentInChildren<Rigidbody>();
            }
            catch { }

            if (_body != null && CoopPlugin.Log != null && Applied < 2)
            {
                string root = "?";
                try { root = CommandSync.Bomber() != null ? CommandSync.Bomber().name : "?"; } catch { }
                CoopPlugin.Log.LogInfo("Pose driver: rigidbody on '" + _body.gameObject.name
                    + "' (bomber root '" + root + "', same object: " + (_body.transform == phys.transform) + ")");
            }
            return _body;
        }

        /// <summary>Per-frame pose follow (guest side only; no-op elsewhere).</summary>
        public static void Tick(float dt)
        {
            if (!_poseValid || dt <= 0f) return;

            _poseAge += dt;
            if (_poseAge > 4f)
            {
                // Host stopped streaming (paused / menu): stop steering.
                _poseValid = false;
                return;
            }

            try
            {
                if (_pendingViewReset)
                {
                    _pendingViewReset = false;
                    RecoverView();
                }

                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                var bs = systems != null ? systems.GetBomberState() : null;
                if (bs == null) return;

                var phys = bs.GetPhysicsModel();
                if (phys == null) return;
                if (phys.IsOnGround()) return;                   // wheels down: physics owns it
                if (CurrentBucket(bs) < 2) return;               // rolling / taking off / landing

                Rigidbody rb = PhysicsBody(phys);
                Transform body = rb != null ? rb.transform : phys.transform;

                // The packet carries BIG (absolute) coordinates, and so does the
                // bomber's BigTransform — that is the frame to compare in. Only the
                // *difference* is used, which is identical in render space, so a
                // floating-origin page change needs no special handling.
                GameObject bomber = CommandSync.Bomber();
                BigTransform bt = bomber != null ? bomber.btransform() : null;
                Vector3d curLog = bt != null ? bt.position : new Vector3d(body.position);

                double dx = _posePos.x - curLog.x;
                double dy = _posePos.y - curLog.y;
                double dz = _posePos.z - curLog.z;
                double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);

                if (double.IsNaN(dist) || double.IsInfinity(dist)) return;

                Vector3 delta = new Vector3((float)dx, (float)dy, (float)dz);

                if (dist > 250.0)
                {
                    // Scene-scale desync (joined mid-flight, floating-origin page
                    // mismatch). A hard re-seat is only allowed high above ground:
                    // dropping the collider onto terrain would fire the velocity
                    // scaled ground damage that used to destroy the aircraft.
                    float above = 0f;
                    try { above = bs.GetAltitudeAboveGround(); } catch { }

                    if (above > 80f)
                    {
                        Vector3 target = body.position + delta;
                        if (rb != null)
                        {
                            rb.position = target;
                            rb.velocity = _poseVel;
                        }
                        body.position = target;
                        RecoverCamera(delta.y);
                        return;
                    }
                }

                float k = 1f - Mathf.Exp(-6f * dt);
                float pullCap = dist > 250.0 ? 120f : 45f;

                if (rb != null)
                {
                    // Velocity-level correction: the aircraft flies the host's
                    // trajectory instead of being dragged onto it.
                    Vector3 want = _poseVel + Vector3.ClampMagnitude(delta * 1.2f, pullCap);
                    rb.velocity = Vector3.Lerp(rb.velocity, want, k);
                    if (!IsFuselageView())
                        DriveRotation(rb, dt);
                }
                else
                {
                    // No rigidbody (should not happen): fall back to a gentle
                    // transform ease, which still works on the physics transform.
                    float t = 1f - Mathf.Exp(-3.5f * dt);
                    body.position = body.position + delta * t;
                    body.rotation = Quaternion.Slerp(body.rotation, _poseRot, t);
                }
            }
            catch (Exception e)
            {
                if (Applied < 3) CoopPlugin.Log.LogWarning("Bomber pose follow failed: " + e.Message);
                _poseValid = false;
            }
        }

        /// <summary>
        /// True while the player is zoomed into the fuselage (interior view). In
        /// that view BomberCamera locks the camera to the bomber's yaw 1:1
        /// (allowCameraScroll=false), so per-frame pose rotation steering would make
        /// the view spin. We only steer position there.
        /// </summary>
        private static bool IsFuselageView()
        {
            try
            {
                if (!_camZoomFieldsResolved)
                {
                    _camZoomFieldsResolved = true;
                    try { _camZoomLevelsField = AccessTools.Field(typeof(BomberCamera), "m_zoomLevels"); } catch { }
                    try { _camCurrentZoomField = AccessTools.Field(typeof(BomberCamera), "m_currentZoomLevel"); } catch { }
                }

                var bc = Singleton<BomberCamera>.Instance;
                if (bc == null || _camZoomLevelsField == null || _camCurrentZoomField == null) return false;

                var levels = _camZoomLevelsField.GetValue(bc) as BomberCamera.ZoomLevel[];
                if (levels == null) return false;

                int idx = (int)_camCurrentZoomField.GetValue(bc);
                if (idx < 0 || idx >= levels.Length) return false;

                // allowCameraScroll=false means "fuselage/interior" view.
                return levels[idx] != null && !levels[idx].m_allowCameraScroll;
            }
            catch { return false; }
        }

        /// <summary>
        /// Steer the body's spin onto the host attitude with a P controller on the
        /// angular velocity. Setting the rotation directly would tear the camera
        /// (BomberCamera integrates the bomber's yaw delta into its orbit angle).
        /// </summary>
        private static void DriveRotation(Rigidbody rb, float dt)
        {
            float angle = Quaternion.Angle(rb.rotation, _poseRot);
            if (angle < 1.5f) return;

            Quaternion delta = _poseRot * Quaternion.Inverse(rb.rotation);
            float a;
            Vector3 axis;
            delta.ToAngleAxis(out a, out axis);
            if (a > 180f) a -= 360f;                    // shortest way round
            if (axis.sqrMagnitude < 0.0001f || float.IsNaN(a)) return;

            if (rb.maxAngularVelocity < 8f) rb.maxAngularVelocity = 8f;

            Vector3 want = axis * (a * Mathf.Deg2Rad * 4f);
            if (want.sqrMagnitude > 144f) want = want.normalized * 12f;
            rb.angularVelocity = Vector3.Lerp(rb.angularVelocity, want, 1f - Mathf.Exp(-8f * dt));
        }

        /// <summary>
        /// Put the camera orbit back behind the aircraft. BomberCamera keeps its own
        /// yaw (m_xRotation) and an external yaw (m_lastXRotationExternal) that it
        /// feeds with the bomber's yaw delta; the v0.6 oscillation pushed both to a
        /// random value, which is why the aircraft could stay off screen. Called once
        /// per mission, the moment pose sync engages (i.e. just after take-off, when
        /// the view is behind the plane anyway).
        /// </summary>
        private static void RecoverView()
        {
            try
            {
                var bc = Singleton<BomberCamera>.Instance;
                if (bc == null) return;

                try { bc.ReCentre(); } catch { }

                if (!_camOrbitFieldsResolved)
                {
                    _camOrbitFieldsResolved = true;
                    _camYawField = AccessTools.Field(typeof(BomberCamera), "m_xRotation");
                    _camLastYawField = AccessTools.Field(typeof(BomberCamera), "m_lastXRotationExternal");
                    _camLastBomberYawField = AccessTools.Field(typeof(BomberCamera), "m_lastBomberXRotation");
                }

                if (_camYawField != null) _camYawField.SetValue(bc, 0f);
                if (_camLastYawField != null) _camLastYawField.SetValue(bc, 0f);
                if (_camLastBomberYawField != null)
                {
                    float yaw = 0f;
                    try
                    {
                        var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                        if (systems != null) yaw = systems.transform.rotation.eulerAngles.y;
                    }
                    catch { }
                    _camLastBomberYawField.SetValue(bc, yaw);
                }

                if (CoopPlugin.Log != null) CoopPlugin.Log.LogInfo("Camera orbit re-centred onto the aircraft.");
            }
            catch { }
        }

        /// <summary>
        /// TrackingCamera only follows the target instantly on X/Z; its height is a
        /// slow spring. After a vertical jump the camera would keep staring at the
        /// old altitude (the plane looks "gone"), so move its rig by the same delta.
        /// </summary>
        private static void RecoverCamera(float deltaY)
        {
            if (Mathf.Abs(deltaY) < 40f) return;
            try
            {
                var bc = Singleton<BomberCamera>.Instance;
                if (bc == null) return;

                if (_camRig == null && !_camFieldResolved)
                {
                    _camFieldResolved = true;
                    _trackingCamField = AccessTools.Field(typeof(BomberCamera), "m_trackingCamera");
                }
                if (_camRig == null && _trackingCamField != null)
                {
                    var tc = _trackingCamField.GetValue(bc) as MonoBehaviour;
                    if (tc != null) _camRig = tc.transform;
                }
                if (_camRig == null) return;

                Vector3 p = _camRig.position;
                p.y += deltaY;
                _camRig.position = p;
            }
            catch { }
        }

        private static void ApplyControlState(int altitudeTarget, bool bailOutOrder, bool emergencyLand,
            byte doorState, byte gearState, bool guestAirborne)
        {
            // These setters are Harmony-patched by ActionSync to capture local player
            // actions. Suppress re-capture while we apply authoritative host state.
            ActionSync.Applying = true;
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems == null) return;

                var bs = systems.GetBomberState();
                if (bs.GetAltitudeTarget() != altitudeTarget)
                    bs.SetAltitudeTarget(altitudeTarget);
                if (bs.IsBailOutOrderActive() != bailOutOrder)
                    bs.SetBailOutOrderActive(bailOutOrder);

                if (emergencyLand && bs.CanToggleEmergencyLand() && !bs.IsDoingEmergencyLand())
                    bs.EmergencyLand();

                var doors = systems.GetBombBayDoors();
                int curDoor = (int)doors.GetState();
                if (curDoor != doorState)
                {
                    if (doorState == (int)BombBayDoors.DoorState.Open) doors.Open();
                    else if (doorState == (int)BombBayDoors.DoorState.Closed) doors.Close();
                    else if (doorState == (int)BombBayDoors.DoorState.Removed) doors.RemoveDoors();
                    // Opening/Closing are transient; only snap to the terminal states.
                }

                // Retracting the gear while the wheels are still on the runway drags
                // the fuselage along the ground and destroys the aircraft, so raising
                // is deferred until the guest is genuinely airborne.
                var gear = systems.GetLandingGear();
                int curGear = (int)gear.GetState();
                if (curGear != gearState)
                {
                    if (gearState == (int)LandingGear.GearState.Raised)
                    {
                        if (guestAirborne) gear.Raise();
                    }
                    else if (gearState == (int)LandingGear.GearState.Lowered) gear.Lower();
                    else if (gearState == (int)LandingGear.GearState.Disabled) gear.Disable();
                }
            }
            catch (Exception e)
            {
                if (Applied < 3) CoopPlugin.Log.LogWarning("Control state sync failed: " + e.Message);
            }
            finally
            {
                ActionSync.Applying = false;
            }
        }

        /// <summary>
        /// Mirrors the host's flight phase. When the host is already airborne but the
        /// guest is still parked, the guest starts the game's own take-off run instead
        /// of being teleported into the air (that teleport was the explosion).
        /// Returns the guest's flight bucket after the call.
        /// </summary>
        private static byte ApplyFlightState(BomberState bs, byte hostBucket)
        {
            byte cur = CurrentBucket(bs);
            if (bs == null) return cur;

            try
            {
                if (hostBucket >= 1 && cur == 0)
                {
                    bool preTakeOff = false;
                    try { preTakeOff = bs.IsPreTakeOff(); } catch { }

                    if (preTakeOff)
                    {
                        CoopPlugin.Log.LogInfo("Host airborne, guest still grounded -> starting local take-off run.");
                        ActionSync.Applying = true;
                        try { bs.TakeOff(); }
                        finally { ActionSync.Applying = false; }
                        cur = 1;
                    }
                }
                else if (hostBucket == 0 && cur == 2)
                {
                    if (Applied < 3)
                        CoopPlugin.Log.LogWarning("Host grounded but guest airborne (ignored; will drift until host takes off).");
                }
            }
            catch (Exception e)
            {
                if (Applied < 3) CoopPlugin.Log.LogWarning("Flight state sync failed: " + e.Message);
            }

            return cur;
        }

        private static void ApplyCrew(PayloadReader r, int crewCount)
        {
            if (crewCount <= 0) return;

            _crewScratch.Clear();
            try
            {
                var spawner = Singleton<CrewSpawner>.Instance;
                if (spawner != null)
                {
                    foreach (var p in spawner.GetAllCrew())
                        if (p != null && p.m_spawnedAvatar != null) _crewScratch.Add(p.m_spawnedAvatar);
                }
            }
            catch { }

            for (int i = 0; i < crewCount; i++)
            {
                bool dead = r.Byte() != 0;
                bool countingDown = r.Byte() != 0;
                bool bailedOut = r.Byte() != 0;

                if (i >= _crewScratch.Count) continue;
                CrewmanAvatar av = _crewScratch[i];
                if (av == null) continue;

                try
                {
                    // Bail-out is irreversible and high impact: force it.
                    if (bailedOut && !av.IsBailedOut())
                        av.BailOutFromExitPoint(null);

                    // Death is authoritative and idempotent.
                    if (dead && !av.GetHealthState().IsDead())
                        av.InstantKill();

                    // Reconcile incapacitation against the host.
                    var hs = av.GetHealthState();
                    if (!dead && !bailedOut)
                    {
                        if (countingDown && !hs.IsCountingDown() && !hs.IsDead())
                        {
                            // Damage only enough to reach zero, so the crewman enters
                            // the 12s countdown rather than dying instantly (an
                            // overDamage > 300 would kill them on the next frame).
                            float h = hs.GetPhysicalHealth();
                            hs.DoDamage(h + 1f);
                        }
                        else if (!countingDown && hs.IsCountingDown() && !hs.IsDead())
                            av.Heal(av.GetCrewman());      // revive (host still has them)
                    }
                }
                catch { }
            }
        }

        private static void ApplyEnemies(GameObject bomber, PayloadReader r, int count)
        {
            List<FighterPlane> fighters = null;
            try { fighters = Singleton<FighterCoordinator>.Instance.GetAllFighters(); }
            catch { }

            int n = Mathf.Clamp(count, 0, MaxEnemies);
            _hostFighterIds.Clear();   // v1.3.10: rebuilt from this snapshot's matches

            // Build a key -> fighter map for stable binding (scratch buffer reused).
            _byKeyScratch.Clear();
            if (fighters != null)
            {
                try
                {
                    var wings = Singleton<FighterCoordinator>.Instance.GetAllWings();
                    if (wings != null)
                    {
                        for (int w = 0; w < wings.Count && w < 255; w++)
                        {
                            FighterWing wing = wings[w];
                            if (wing == null) continue;
                            var list = wing.GetAllFighters();
                            for (int k = 0; k < list.Count; k++)
                                _byKeyScratch[(ushort)((w << 8) | (k & 0xFF))] = list[k];
                        }
                    }
                }
                catch { }
            }

            int fc = fighters != null ? fighters.Count : 0;
            if (_usedScratch.Length < fc) _usedScratch = new bool[fc];
            for (int i = 0; i < fc; i++) _usedScratch[i] = false;

            for (int i = 0; i < n; i++)
            {
                ushort key = r.UShort();
                Vector3 local = new Vector3(r.Float(), r.Float(), r.Float());
                Quaternion rot = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
                bool dead = r.Byte() != 0;

                Vector3 world = bomber.transform.TransformPoint(local);

                // 1) stable key lookup first — but only when the keyed fighter is
                // plausibly the same aircraft. v1.3.6: the (wing index, fighter
                // index) key is only stable while both machines spawned the same
                // waves in the same order; after a late join into a running mission
                // or a wave mismatch the indices refer to different aircraft, and
                // trusting the key would teleport the host's fighters onto the
                // wrong guest fighters. A key match hundreds of metres away is such
                // a mismatch -> fall through to nearest-distance matching instead.
                FighterPlane fp = null;
                int fpIndex = -1;
                if (key != 0xFFFF && _byKeyScratch.TryGetValue(key, out fp))
                {
                    for (int f = 0; f < (fighters != null ? fighters.Count : 0); f++)
                        if (fighters[f] == fp) { fpIndex = f; break; }
                    if (fp != null && fpIndex >= 0)
                    {
                        float keyDist = (fp.transform.position - world).sqrMagnitude;
                        if (keyDist > 120f * 120f) { fp = null; fpIndex = -1; }
                    }
                }

                // 2) fall back to nearest un-used fighter.
                if (fp == null || fpIndex < 0 || (fpIndex >= 0 && _usedScratch[fpIndex]))
                {
                    int best = -1;
                    float bestDist = float.MaxValue;
                    for (int f = 0; f < (fighters != null ? fighters.Count : 0); f++)
                    {
                        if (_usedScratch[f] || fighters[f] == null) continue;
                        float d = (fighters[f].transform.position - world).sqrMagnitude;
                        if (d < bestDist) { bestDist = d; best = f; }
                    }
                    if (best < 0) continue;
                    fp = fighters[best];
                    fpIndex = best;
                }

                _usedScratch[fpIndex] = true;
                try { _hostFighterIds.Add(fp.GetInstanceID()); } catch { }

                try
                {
                    float dist = (fp.transform.position - world).magnitude;
                    if (dist > 1.5f && dist < 600f)
                        fp.transform.position = world;

                    fp.transform.rotation = Quaternion.Slerp(fp.transform.rotation, rot, 0.35f);

                    if (dead)
                    {
                        try
                        {
                            if (!fp.IsDestroyed()) fp.SetDestroyed(true, false, true);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }
}

// ------------------------------------------------------------------
// v1.0.5 camera orbit wrap fix
// ------------------------------------------------------------------

/// <summary>
/// BomberCamera.Update keeps an "external" camera orbit angle and feeds it every
/// frame with the bomber's yaw delta:
///
///     float y = bomber.eulerAngles.y;             // [0, 360)
///     float d = y - m_lastBomberXRotation;        // raw difference
///     m_lastXRotationExternal += d;
///
/// `Transform.eulerAngles.y` is clamped to [0,360), so when the aircraft yaw rolls
/// across the 0/360 seam the raw difference jumps from ±2° to ±358° and the camera
/// spins a full turn in one frame. In co-op the guest's yaw is continuously
/// corrected by StateSync, so it crosses the seam far more often than in single
/// player — which is why "zoomed-in view spins around" shows up specifically on the
/// guest. This postfix runs before the delta is consumed and re-seats
/// m_lastBomberXRotation into the same 360° winding as the current yaw, so the
/// delta is always the true shortest-path angle. The camera field list is identical
/// to StateSync.RecoverView's, which already resolves these fields.
/// </summary>
[HarmonyPatch(typeof(BomberCamera), "Update")]
internal static class P_BomberCamera_YawWrap
{
    private static FieldInfo _lastBomberYaw;

    static void Prefix(BomberCamera __instance)
    {
        try
        {
            if (_lastBomberYaw == null)
                _lastBomberYaw = AccessTools.Field(typeof(BomberCamera), "m_lastBomberXRotation");
            if (_lastBomberYaw == null) return;

            float current = 0f;
            try
            {
                var systems = Singleton<BomberSpawn>.Instance.GetBomberSystems();
                if (systems != null && systems.transform != null)
                    current = systems.transform.rotation.eulerAngles.y;
                else
                    return;
            }
            catch { return; }

            // Normalise the stored reference into [0,360) first.
            float last = (float)_lastBomberYaw.GetValue(__instance);
            last = ((last % 360f) + 360f) % 360f;

            // Choose the winding of `last` that is closest to `current` (both are
            // now in [0,360)), so current-last is the shortest-path delta in
            // (-180,180] rather than a ±358° seam jump.
            float candidate = last;
            if (candidate - current > 180f) candidate -= 360f;
            else if (current - candidate > 180f) candidate += 360f;

            _lastBomberYaw.SetValue(__instance, candidate);
        }
        catch { }
    }
}
