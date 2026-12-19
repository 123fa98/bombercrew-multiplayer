using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Coop
{
    /// <summary>
    /// Bomber Crew co-op: up to four independent game instances (1 host + 3 guests),
    /// each with its own camera, cursor and selected crewman. Player actions are
    /// translated into semantic commands, replayed on every other instance, and
    /// the host keeps the battle state aligned.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class CoopPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "workbuddy.bombercrew.coop";
        public const string PluginName = "Bomber Crew Co-op (Independent Views)";
        public const string PluginVersion = "1.3.23";

        internal static ManualLogSource Log;
        public static CoopPlugin Local;

        // v1.3.19: main-thread watchdog + step marker. Diagnoses "the guest window
        // stops responding right after the host starts a mission": a 1 s background
        // thread logs "WATCHDOG: main thread stalled Ns at step [..]" (and when it
        // resumes) so LogOutput.log tells exactly which sync step blocked.
        private static volatile string _step = "boot";
        private static int _hbTick;
        private static bool _watchStarted;

        internal static void MarkStep(string s) { _step = s; }

        private static void EnsureWatchdog()
        {
            if (_watchStarted) return;
            _watchStarted = true;
            _hbTick = Environment.TickCount;
            try
            {
                var t = new System.Threading.Thread(WatchdogLoop)
                { IsBackground = true, Name = "CoopWatchdog" };
                t.Start();
            }
            catch { }
        }

        private static void WatchdogLoop()
        {
            bool stalled = false;
            int lastLog = 0;
            int startTick = Environment.TickCount;
            while (true)
            {
                try
                {
                    System.Threading.Thread.Sleep(1000);
                    int now = Environment.TickCount;
                    if (unchecked(now - startTick) < 8000) continue;   // startup grace
                    int age = unchecked(now - _hbTick);
                    if (age > 4000)
                    {
                        if (!stalled || unchecked(now - lastLog) > 5000)
                        {
                            lastLog = now;
                            if (Log != null)
                                Log.LogWarning("WATCHDOG: main thread stalled " + (age / 1000)
                                    + "s at step [" + _step + "]");
                        }
                        stalled = true;
                    }
                    else if (stalled)
                    {
                        stalled = false;
                        if (Log != null)
                            Log.LogWarning("WATCHDOG: main thread resumed, step [" + _step + "]");
                    }
                }
                catch { }
            }
        }

        private ConfigEntry<int> _port;
        private ConfigEntry<int> _syncHz;
        private ConfigEntry<string> _lastIp;

        private NetHost _host;
        private NetGuest _guest;

        private float _stateTimer;
        private bool _menuOpen = true;
        private string _ipText = "";
        private string _status = "";
        private float _statusUntil;
        private GUIStyle _label, _button, _box, _textField, _title, _ok, _warn, _dim;
        private bool _stylesReady;
        private Rect _windowRect = new Rect(20f, 20f, 420f, 540f);

        // session state polling (host): detect scene/mode/slot changes and broadcast
        private string _lastSessionScene = "";
        private byte _lastSessionPhase = 255;
        private byte _lastSessionMode = 255;
        private int _lastSessionSlot = -2;
        private string _lastSessionVariant = "\x00init\x00";   // v1.2.2 endless pack
        private float _sessionPollTimer;

        // v1.1.4: guest connection edge detection (reset session tracking on drop
        // so a reconnect re-evaluates the host's snapshot instead of ignoring it).
        private bool _wasGuestConnected;

        // v1.2.5: join ids whose late-join session snapshot could not be built yet
        // (host in a transient/loading scene when they connected). Retried every
        // frame until the host's scene settles.
        private readonly List<int> _pendingJoinSnapshots = new List<int>();

        // diagnostics
        private bool _debugDump;
        private bool _debugLog;
        private float _debugTimer;
        private float _dumpTimer;
        private string _dumpScene = "";
        private int _dumpCount;
        private string _testCmdPath;
        private bool _testCmdSent;
        private float _testCmdTimer;
        private float _testCmdDelay = 5f;

        /// <summary>
        /// The host is the authority as soon as it starts listening, even before
        /// anyone joins (and after everyone leaves). Previously IsHost required a
        /// connected guest, which made a lone host look like a follower and broke
        /// session authority as soon as all guests disconnected.
        /// </summary>
        public bool IsHost
        {
            get { return _host != null && _host.Listening; }
        }

        public bool IsGuest
        {
            get { return _guest != null && _guest.Connected; }
        }

        public bool IsOnline
        {
            get { return IsHost || IsGuest; }
        }

        /// <summary>Number of players in the room including the host.</summary>
        public int PlayerCount
        {
            get { return IsHost ? 1 + _host.ClientCount : (IsGuest ? 2 : 1); }
        }

        public void SendCommand(byte[] payload)
        {
            // v1.2.1: never emit sync commands while we are programmatically following
            // the host's session flow (LoadGame / GoToMission / ResetEndlessMode ...).
            // Those game-side flows can call captured setters that are NOT player input
            // — e.g. EndlessModeGameFlow.ResetEndlessMode -> SetLoadout ->
            // SetUpgrade / SetUpgradeDetail / SetBalance / SetEquippedFor / SetName —
            // and those edits must not be sent back to the host as if a guest had made
            // them (that would overwrite the host's loadout / balance with the guest's
            // copy mid-follow). SessionFollow.Run(...) is the only place that sets
            // Following, and it runs synchronously with no user input handling inside.
            if (SessionHooks.Following) return;
            // Host: broadcast to every guest. Guest: upload to the host, which
            // replays it locally and relays it to the other guests.
            if (_host != null && _host.Listening) _host.SendCommand(payload);
            if (_guest != null && _guest.Connected) _guest.SendCommand(payload);
        }

        /// <summary>Host -> all guests session message (save slot / airbase / mission flow).</summary>
        public void SendSession(byte[] payload)
        {
            if (_host != null && _host.Listening) _host.SendSession(payload);
        }

        /// <summary>Host -> all guests world-state snapshot (pose / velocity / flight
        /// state / crew / enemies / control state). Used by ForceSync to push a full
        /// world snapshot on demand, in addition to the 10 Hz stream.</summary>
        public void SendState(byte[] snapshot)
        {
            if (_host != null && _host.Listening) _host.SendState(snapshot);
        }

        private void Awake()
        {
            Log = Logger;
            Local = this;

            // Keep simulating while the window is in the background (also lets two
            // instances run side by side on one machine for testing).
            try { Application.runInBackground = true; } catch { }

            _port = Config.Bind("Network", "Port", NetHost.DefaultPort, "TCP port used when hosting");
            _syncHz = Config.Bind("Network", "SyncHz", 10, "World state sync rate (packets per second)");
            _lastIp = Config.Bind("Network", "LastIp", "127.0.0.1", "Last IP you joined (remembered)");
            _ipText = _lastIp.Value;

            var harmony = new Harmony(PluginGuid);
            try
            {
                harmony.PatchAll();
            }
            catch (Exception e)
            {
                // A single failing patch class must not take the whole sync down.
                Log.LogError("Harmony PatchAll failed: " + e);
            }

            // Report how many game methods actually got patched. If an action type
            // never syncs, this number (and the Harmony errors above it) tells us
            // immediately whether the capture hook was installed at all.
            try
            {
                // The bomber's own parts (fuselage / engines / crewman) all override
                // DamageGetPassthrough separately; there is no common virtual entry
                // point to hang an attribute patch on, so install them by reflection.
                int hull = UnitSync.InstallHullPatches(harmony);
                Log.LogInfo("Hull damage hooks installed on " + hull + " bomber part types.");

                // Support-ability timers. Also installed by hand: a bad hook here must
                // not abort the PatchAll sweep above and take every other channel down.
                int ability = AbilityPatches.Install(harmony);
                Log.LogInfo("Ability timer hooks installed on " + ability + "/2 methods.");

                int patched = 0;
                foreach (var m in harmony.GetPatchedMethods()) patched++;
                Log.LogInfo("Harmony patched " + patched + " game methods.");
                VerifyPatch(typeof(BombLoad), "DropBombs");
                VerifyPatch(typeof(StationGunner), "Focus");
                VerifyPatch(typeof(StationNavigator), "SetCustomNavigationPoint", typeof(Vector3));
                VerifyPatch(typeof(BomberState), "TakeOff");
                // v0.8 combat / mission sync hooks
                VerifyPatch(typeof(MissionTarget), "DamageGetPassthrough", typeof(float), typeof(DamageSource));
                // v1.3.11: mission boats are targets too
                VerifyPatch(typeof(BombBoat), "DamageGetPassthrough", typeof(float), typeof(DamageSource));
                VerifyPatch(typeof(FriendlyBoat), "DamageGetPassthrough", typeof(float), typeof(DamageSource));
                // v1.3.12: bomb-bay load config sync
                VerifyPatch(typeof(BombBay), "SetBombLoadType", typeof(BombLoadConfig));
                VerifyPatch(typeof(FighterPlane), "Damage", typeof(float), typeof(object));
                VerifyPatch(typeof(TaggableItem), "SetTagComplete");
                // BomberNavigation has two SetNavigationPoint overloads: name-only
                // lookup is ambiguous, so ask for the exact signature.
                VerifyPatch(typeof(BomberNavigation), "SetNavigationPoint",
                    typeof(BomberNavigation.NavigationPoint));
                // v0.9.1 ability timers
                VerifyPatch(typeof(SkillRefreshTimer.SkillTimer), "Start",
                    typeof(float), typeof(float));
                VerifyPatch(typeof(SkillRefreshTimer.SkillTimer), "FinishEarly");
                // v1.0 ESC pause repair
                VerifyPatch(typeof(MainActionButtonMonitor), "Update");
                // v1.0.5 zoom-view camera rotation fix
                VerifyPatch(typeof(BomberCamera), "Update");
                // v1.0.9 crew interactions / fuel transfer / station lock / keyboard speed
                VerifyPatch(typeof(ContextControl), "DoInteraction",
                    typeof(InteractiveItem.Interaction), typeof(InteractiveItem));
                VerifyPatch(typeof(Station), "SetLockedInStation", typeof(bool));
                VerifyPatch(typeof(EngineerStationPanel), "Update");
                VerifyPatch(typeof(MissionSpeedControls), "Update");
                // v1.1.0 airbase crew management (representative hooks; the rest are
                // covered by tools/VerifyPatches + ActionAudit).
                VerifyPatch(typeof(SaveData), "AddNewCrewman", typeof(Crewman));
                VerifyPatch(typeof(Crewman), "TrainSecondarySkill", typeof(Crewman.SpecialisationSkill));
                VerifyPatch(typeof(Crewman), "ChangeBodyType");
                // v1.1.1 bomber name
                VerifyPatch(typeof(BomberUpgradeConfig), "SetName", typeof(string));
                // v1.1.3 host-driven mission end / debrief reload
                VerifyPatch(typeof(GameFlow), "ToDebrief");
                VerifyPatch(typeof(DebriefingScreen), "OnExitClick");
                // v1.1.4 guest cannot quit the session's flow to the main menu
                VerifyPatch(typeof(GameFlow), "ReturnToMainMenu");
                // v1.1.5 endless-mode debrief reload
                VerifyPatch(typeof(EndlessDebriefingScreen), "OnExitDebrief");
                // v1.1.6 replayed bombs/rockets deal no duplicate damage
                VerifyPatch(typeof(ExternalDamageExplicit), "DoDamage", typeof(float));
                VerifyPatch(typeof(ExternalDamageExplicit), "DoDamage");
                VerifyPatch(typeof(ProjectileEffectRocketHomingPlayer), "TriggerEffect",
                    typeof(Vector3), typeof(Vector3), typeof(float), typeof(float),
                    typeof(LayerMask), typeof(Vector3), typeof(object), typeof(ProjectileType));
                // v1.3.2 fire-area (electrical fire) sync
                VerifyPatch(typeof(FireArea), "Update");
                VerifyPatch(typeof(FireArea), "StartFire", typeof(int));
            }
            catch (Exception e)
            {
                Log.LogWarning("Patch verification failed: " + e.Message);
            }

            _host = new NetHost();
            _guest = new NetGuest();

            _debugDump = Environment.GetEnvironmentVariable("BCDM_DUMP") == "1";
            _debugLog = Environment.GetEnvironmentVariable("BCDM_DEBUG") == "1";
            try
            {
                _testCmdDelay = float.Parse(Environment.GetEnvironmentVariable("BCDM_TEST_DELAY") ?? "5");
            }
            catch { _testCmdDelay = 5f; }
            _testCmdPath = Environment.GetEnvironmentVariable("BCDM_TEST_CMD");

            Log.LogInfo(PluginName + " v" + PluginVersion + " loaded. F8 = co-op menu. "
                + "Protocol v" + NetIo.PROTOCOL_VERSION + ", up to "
                + (NetHost.MaxClients + 1) + " players (1 host + " + NetHost.MaxClients + " guests).");
            EnsureWatchdog();
            AutoStartFromEnvironment();
        }

        /// <summary>Log whether one specific game method really carries a patch.</summary>
        private static void VerifyPatch(Type type, string method, params Type[] args)
        {
            try
            {
                MethodInfo mi = AccessTools.Method(type, method, args);
                if (mi == null)
                {
                    Log.LogWarning("Patch check: " + type.Name + "." + method + " not found!");
                    return;
                }
                var info = Harmony.GetPatchInfo(mi);
                int n = info == null ? 0 : info.Prefixes.Count + info.Postfixes.Count;
                if (n == 0) Log.LogWarning("Patch check: " + type.Name + "." + method + " has NO patch (action will not sync).");
            }
            catch (Exception e)
            {
                Log.LogWarning("Patch check failed for " + type.Name + "." + method + ": " + e.Message);
            }
        }

        private void OnDestroy()
        {
            if (_host != null) _host.Stop();
            if (_guest != null) _guest.Disconnect();
            if (Local == this) Local = null;
        }

        /// <summary>Test hook: BCDM_AUTO=host | join | join:&lt;ip&gt;</summary>
        private void AutoStartFromEnvironment()
        {
            string auto = Environment.GetEnvironmentVariable("BCDM_AUTO");
            if (string.IsNullOrEmpty(auto)) return;

            if (auto.StartsWith("join"))
            {
                string ip = "127.0.0.1";
                int colon = auto.IndexOf(':');
                if (colon > 0) ip = auto.Substring(colon + 1);
                Log.LogInfo("Auto-join " + ip + ":" + _port.Value);
                _guest.Connect(ip, _port.Value);
            }
            else if (auto == "host")
            {
                Log.LogInfo("Auto-host on port " + _port.Value);
                StartHost();
            }
        }

        private void Update()
        {
            try
            {
                _hbTick = Environment.TickCount;      // v1.3.19 watchdog heartbeat
                MarkStep("update:start");
                if (Input.GetKeyDown(KeyCode.F8)) _menuOpen = !_menuOpen;

                // Replay any queued actions once the bomber exists (both sides).
                ActionSync.ReplayPending();
                MarkStep("update:replayPending");

                // Guest: ease the aircraft onto the host pose every frame (smooth,
                // instead of one jump per 10 Hz packet).
                StateSync.Tick(Time.deltaTime);
                MarkStep("update:stateTick");

                // Both sides: flush batched damage; host publishes authoritative
                // target health / tags and the objective checklist.
                CombatSync.Tick(Time.deltaTime);
                MarkStep("update:combatTick");

                // Both sides: aircraft integrity, bomb racks, turret stations.
                UnitSync.Tick(Time.deltaTime);
                MarkStep("update:unitTick");

                // Both sides: support ability timers (cooldown / active buff).
                AbilitySync.Tick(Time.deltaTime);
                MarkStep("update:abilityTick");

                // ESC repair is driven by PauseFix from MainActionButtonMonitor.Update,
                // so it keeps working even if another sync tick throws here.

                // Host: replay guest commands, relay them to the other guests,
                // publish world state.
                if (_host != null && _host.Listening)
                {
                    MarkStep("host:inbox");
                    NetHost.InMsg msg;
                    // v1.3.20: bound the per-frame drain: a command flood must never
                    // starve the game's main thread (leftover messages keep their
                    // order and are handled on the following frames).
                    int hostBudget = 200;
                    while (hostBudget-- > 0 && _host.TryDequeueInbox(out msg))
                    {
                        if (msg.Type != NetIo.MSG_CMD) continue;
                        MarkStep("host:applyCmd kind=" + (msg.Payload != null && msg.Payload.Length > 0 ? msg.Payload[0] : 255));
                        try { CommandSync.Apply(msg.Payload); }
                        catch (Exception e) { Log.LogWarning("Host replay failed: " + e.Message); }
                        // The host already executed it locally; the originator
                        // executed it on its own machine. Relay to the rest only.
                        //
                        // v1.1.2 EXCEPTION: a guest's KIND_HULL upload was SWALLOWED
                        // on the guest (OnBomberPartDamage returns false there; the
                        // host is the single owner of aircraft damage). The originator
                        // therefore has NOT applied it — it must receive the host's
                        // echoed application too, otherwise the damage a guest just
                        // caused never shows on that guest's own aircraft.
                        bool echoToOriginator = msg.Payload != null && msg.Payload.Length > 0
                            && msg.Payload[0] == UnitSync.KIND_HULL;
                        if (echoToOriginator) _host.SendCommand(msg.Payload);
                        else _host.RelayCommand(msg.Payload, msg.SenderId);
                    }

                    // Late joiners get a session snapshot addressed ONLY to them.
                    // A broadcast here would replay LoadGame on guests already in
                    // flight and drag everyone back to the airbase.
                    int joinedId;
                    while (_host.TryTakeJoin(out joinedId))
                    {
                        // v1.2.5: queue it — the snapshot can only be built in a
                        // stable scene; if the host is mid-load (transient scene)
                        // the old code silently dropped it and the newcomer got
                        // nothing until the next scene change (or forever, if the
                        // host settled back into the same session state).
                        _pendingJoinSnapshots.Add(joinedId);
                    }

                    // Deliver pending join snapshots as soon as the host's scene is stable.
                    if (_pendingJoinSnapshots.Count > 0)
                    {
                        byte[] snapshot = SessionSync.BuildFromScene();
                        if (snapshot != null)
                        {
                            var online = _host.GetClients();
                            for (int i = _pendingJoinSnapshots.Count - 1; i >= 0; i--)
                            {
                                int id = _pendingJoinSnapshots[i];
                                bool stillHere = false;
                                for (int k = 0; k < online.Length; k++)
                                    if (online[k].Id == id) { stillHere = true; break; }
                                if (!stillHere) { _pendingJoinSnapshots.RemoveAt(i); continue; }
                                _host.SendSessionTo(id, snapshot);
                                Log.LogInfo("Sent session snapshot to new guest #" + id);
                                _pendingJoinSnapshots.RemoveAt(i);
                            }
                        }
                    }

                    if (_host.Connected)
                    {
                        _stateTimer += Time.unscaledDeltaTime;
                        float interval = 1f / Mathf.Clamp(_syncHz.Value, 1, 30);
                        if (_stateTimer >= interval)
                        {
                            _stateTimer = 0f;
                            MarkStep("host:buildState");
                            byte[] st = StateSync.Build();
                            MarkStep("host:sendState");
                            _host.SendState(st);
                        }

                        // v1.1.1: ~1 Hz host reconciliation of continuous/slow state
                        // (fuel levels, station locks, missile counters).
                        MarkStep("host:periodic");
                        PeriodicSync.HostTick(Time.unscaledDeltaTime);

                        // Host: poll session state and broadcast on change (reliable
                        // regardless of which flow path the game took).
                        _sessionPollTimer += Time.unscaledDeltaTime;
                        if (_sessionPollTimer >= 0.5f)
                        {
                            _sessionPollTimer = 0f;
                            MarkStep("host:pollSession");
                            PollAndPublishSession();
                            MarkStep("host:sendObj");
                            CombatSync.SendObjectives();
                        }
                    }
                }

                // Guest: replay host commands, ease onto host state.
                if (_guest != null && _guest.Connected)
                {
                    MarkStep("guest:inbox");
                    NetGuest.InMsg msg;
                    // v1.3.20: same per-frame budget as the host inbox.
                    int guestBudget = 200;
                    while (guestBudget-- > 0 && _guest.TryDequeueInbox(out msg))
                    {
                        if (msg.Type == NetIo.MSG_CMD)
                        {
                            MarkStep("guest:applyCmd kind=" + (msg.Payload != null && msg.Payload.Length > 0 ? msg.Payload[0] : 255));
                            CommandSync.Apply(msg.Payload);
                        }
                    }

                    // v1.0.8: drive a staged mission follow (queued from a phase=2
                    // snapshot) on later frames, once the scene has settled.
                    MarkStep("guest:tickFollow");
                    SessionSync.TickMissionFollow();

                    byte[] session = _guest.TakeLatestSession();
                    if (session != null)
                    {
                        MarkStep("guest:applySession phase=" + (session.Length > 1 ? session[1] : 255) + " len=" + session.Length);
                        Log.LogInfo("Session taken: phase=" + (session.Length > 1 ? session[1] : 255)
                            + " len=" + session.Length);
                        SessionSync.Apply(session);
                    }

                    byte[] state = _guest.TakeLatestState();
                    if (state != null)
                    {
                        MarkStep("guest:applyState");
                        StateSync.Apply(state);
                        // Guest only trusts the host's aircraft while packets flow.
                        UnitSync.NoteHostPacket();
                    }
                    MarkStep("guest:after");
                }

                // v1.1.4: guest dropped (user clicked disconnect or connection lost):
                // forget the applied session key and drop stale pending commands so a
                // reconnect re-syncs from the host's current snapshot.
                {
                    bool guestNow = _guest != null && _guest.Connected;
                    if (_wasGuestConnected && !guestNow)
                    {
                        try { SessionSync.ResetApplied(); } catch { }
                        try { ActionSync.ClearPendingActions(); } catch { }
                        try { InteractionSync.Reset(); } catch { }
                    }
                    _wasGuestConnected = guestNow;
                }

                if (_guest != null && !_guest.Connected && !_guest.Connecting && !string.IsNullOrEmpty(_guest.LastError))
                    SetStatus("连接失败: " + _guest.LastError, 3f);

                RunDiagnostics();
            }
            catch (Exception e)
            {
                Log.LogWarning("Update error: " + e);
            }
        }

        // ESC / pause repair lives in Sync/PauseFix.cs. It is driven by a Harmony
        // postfix on MainActionButtonMonitor.Update rather than from here, so a
        // throwing sync tick can never disable the pause key.

        /// <summary>
        /// Diagnostic-only helpers driven by environment variables (BCDM_DUMP / BCDM_TEST_CMD).
        /// </summary>
        private void RunDiagnostics()
        {
            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }

            if (_debugLog)
            {
                _debugTimer += Time.unscaledDeltaTime;
                if (_debugTimer > 5f)
                {
                    _debugTimer = 0f;
                    string who = (_host != null && _host.Listening) ? "HOST" : "GUEST";
                    bool bomber = CommandSync.Bomber() != null;
                    bool campaignScreen = false;
                    try { campaignScreen = Singleton<UIScreenManager>.Instance.IsScreenActive("CampaignMenuScreen"); } catch { }
                    Log.LogInfo("DBG " + who + " scene=" + scene + " online=" + IsOnline + " bomber=" + bomber
                        + " campaignScreen=" + campaignScreen
                        + " statesOut=" + (_host != null ? _host.StatesSent : 0)
                        + " statesIn=" + (_guest != null ? _guest.StatesReceived : 0)
                        + " stateApplied=" + StateSync.Applied
                        + " cmdOut=" + CommandSync.Sent
                        + " cmdApplied=" + CommandSync.Applied
                        + " cmdFailed=" + CommandSync.Failed
                        + " actOut=" + ActionSync.Sent
                        + " actApplied=" + ActionSync.Applied
                        + " abStartOut=" + AbilitySync.StartsOut + " abCancelOut=" + AbilitySync.CancelOut
                        + " abStartIn=" + AbilitySync.StartsIn + " abCancelIn=" + AbilitySync.CancelIn
                        + " abStateIn=" + AbilitySync.StatesIn + " abFail=" + AbilitySync.Failures);
                }
            }

            if (_debugDump)
            {
                if (scene != _dumpScene) { _dumpScene = scene; _dumpTimer = 0f; _dumpCount = 0; }
                _dumpTimer += Time.unscaledDeltaTime;
                if (_dumpTimer > 4f && _dumpCount < 2)
                {
                    _dumpTimer = 0f;
                    _dumpCount++;
                    Log.LogInfo("UI dump in scene '" + scene + "':");
                    var items = FindObjectsOfType<tk2dUIItem>();
                    int shown = 0;
                    for (int i = 0; i < items.Length && shown < 40; i++)
                    {
                        if (items[i] == null) continue;
                        Log.LogInfo("  UI: " + ItemPath.Of(items[i].transform));
                        shown++;
                    }
                }
            }

            bool testReady = (_host != null && _host.Connected) || (_guest != null && _guest.Connected);
            if (!string.IsNullOrEmpty(_testCmdPath) && !_testCmdSent && testReady)
            {
                _testCmdTimer += Time.unscaledDeltaTime;
                if (_testCmdTimer > _testCmdDelay)
                {
                    _testCmdSent = true;
                    var w = new PayloadWriter();
                    w.Byte(CommandSync.KIND_CLICK);
                    w.Byte(255);
                    w.Byte(0);
                    w.Float(0f); w.Float(0f); w.Float(0f);
                    w.Str(_testCmdPath);
                    SendCommand(w.ToArray());
                    CommandSync.Sent++;
                    Log.LogInfo("TEST: sent synthetic command for " + _testCmdPath);
                }
            }
        }

        // ------------------------------------------------------------------
        // host / guest start-stop
        // ------------------------------------------------------------------
        private void StartHost()
        {
            _pendingJoinSnapshots.Clear();
            _host.Start(_port.Value);
            SetStatus("房间已创建，最多 " + (NetHost.MaxClients + 1) + " 人（房主 + "
                + NetHost.MaxClients + " 位加入者）", 4f);
        }

        private void StopHost()
        {
            _pendingJoinSnapshots.Clear();
            if (_host != null) _host.Stop();
            SetStatus("房间已关闭", 2f);
        }

        private void SetStatus(string msg, float seconds)
        {
            _status = msg;
            _statusUntil = Time.realtimeSinceStartup + seconds;
        }

        // ------------------------------------------------------------------
        // UI
        // ------------------------------------------------------------------

        private void PrepareStyles()
        {
            if (_stylesReady) return;
            _stylesReady = true;

            Font f = null;
            try { f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 14); } catch { }

            _label = new GUIStyle(GUI.skin.label);
            _box = new GUIStyle(GUI.skin.box);
            _button = new GUIStyle(GUI.skin.button);
            _textField = new GUIStyle(GUI.skin.textField);
            _title = new GUIStyle(GUI.skin.label);
            _ok = new GUIStyle(GUI.skin.label);
            _warn = new GUIStyle(GUI.skin.label);
            _dim = new GUIStyle(GUI.skin.label);

            if (f != null)
            {
                _label.font = f; _box.font = f; _button.font = f; _textField.font = f;
                _title.font = f; _ok.font = f; _warn.font = f; _dim.font = f;
            }

            _label.fontSize = 14;
            _button.fontSize = 14;
            _textField.fontSize = 14;
            _box.fontSize = 14;
            _box.padding = new RectOffset(12, 12, 10, 10);

            _title.fontSize = 15;
            _title.fontStyle = FontStyle.Bold;
            _ok.fontSize = 14;
            _ok.normal.textColor = new Color(0.45f, 0.95f, 0.45f);
            _warn.fontSize = 14;
            _warn.normal.textColor = new Color(1f, 0.85f, 0.35f);
            _dim.fontSize = 12;
            _dim.normal.textColor = new Color(0.72f, 0.72f, 0.72f);
            _dim.wordWrap = true;
        }

        private void OnGUI()
        {
            PrepareStyles();

            if (_menuOpen)
            {
                // v1.2.9: GUILayout.Window auto-sizes its height to the content. The
                // fixed 420x540 GUI.Window clipped everything below ~540px — with the
                // per-channel counters added since v1.0.9 (and the v1.2.8 session line)
                // the bottom rows (会话 / 去重 / footer) were cut off in host mode
                // (IP list + 3 member rows + 11 counter rows > 540px).
                _windowRect = GUILayout.Window(0xBC0F, _windowRect, DrawWindow,
                    "Bomber Crew 联机 v" + PluginVersion);
                // keep the window on screen if the content got tall
                if (_windowRect.y + _windowRect.height > Screen.height)
                    _windowRect.y = Mathf.Max(0f, Screen.height - _windowRect.height);
                if (_windowRect.x + _windowRect.width > Screen.width)
                    _windowRect.x = Mathf.Max(0f, Screen.width - _windowRect.width);
            }

            if (!string.IsNullOrEmpty(_status) && Time.realtimeSinceStartup < _statusUntil)
            {
                var old = GUI.color;
                GUI.color = new Color(0f, 0f, 0f, 0.6f);
                GUI.DrawTexture(new Rect(12f, Screen.height - 40f, 620f, 28f), Texture2D.whiteTexture);
                GUI.color = old;
                GUI.Label(new Rect(20f, Screen.height - 36f, 900f, 24f), _status, _label);
            }
        }

        private void DrawWindow(int id)
        {
            bool listening = _host != null && _host.Listening;
            bool guestConnected = _guest != null && _guest.Connected;
            bool guestConnecting = _guest != null && _guest.Connecting;

            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }

            GUILayout.BeginVertical();

            // ---- role / state -------------------------------------------------
            GUILayout.BeginHorizontal();
            if (listening)
                GUILayout.Label("● 房主 · " + (1 + _host.ClientCount) + "/"
                    + (NetHost.MaxClients + 1) + " 人在线", _host.ClientCount > 0 ? _ok : _warn);
            else if (guestConnected)
                GUILayout.Label("● 已加入房主 · 我是 #" + _guest.ClientId, _ok);
            else if (guestConnecting)
                GUILayout.Label("● 正在连接…", _warn);
            else
                GUILayout.Label("● 未联机", _dim);

            GUILayout.FlexibleSpace();
            GUILayout.Label(scene, _dim);
            GUILayout.EndHorizontal();

            GUILayout.Space(4);

            // v1.3.18: one-click diagnostics export for bug reports: writes
            // BepInEx/CoopDiag.txt = version / role / session key / every F8
            // counter + the tail of LogOutput.log.
            if (GUILayout.Button("导出诊断（写入 BepInEx/CoopDiag.txt）", _button, GUILayout.Height(24)))
                ExportDiagnostics();

            if (listening)
            {
                // ---- hosting ---------------------------------------------------
                var ipList = NetHost.GetLocalIPv4();
                GUILayout.Label("把下面的 IP 发给对方（端口 " + _port.Value + "）：", _label);
                if (ipList.Count == 0)
                {
                    GUILayout.Label("未找到本机 IPv4，检查网络连接", _warn);
                }
                for (int i = 0; i < ipList.Count; i++)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("  " + ipList[i], _title);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("复制", _button, GUILayout.Width(64), GUILayout.Height(22)))
                    {
                        try { GUIUtility.systemCopyBuffer = ipList[i]; SetStatus("已复制 " + ipList[i], 2f); }
                        catch { SetStatus("复制失败，请手动记录 IP", 2f); }
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.Space(6);
                GUILayout.Label("房间成员（" + (1 + _host.ClientCount) + "/"
                    + (NetHost.MaxClients + 1) + "）：", _label);
                GUILayout.Label("  #0  房主（我）  localhost", _dim);
                var members = _host.GetClients();
                for (int i = 0; i < members.Length; i++)
                    GUILayout.Label("  #" + members[i].Id + "  " + members[i].Name
                        + "  " + members[i].EndPoint, _dim);
                if (_host.ClientCount >= NetHost.MaxClients)
                    GUILayout.Label("  房间已满，新连接会被拒绝", _warn);

                GUILayout.Space(6);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("强制同步", _button, GUILayout.Height(26)))
                {
                    // Host: push the entire authoritative state to every guest in
                    // one packet (fuel / bomb racks / gun ammo / engines / system
                    // failures / extinguishers / gear / doors / objectives).
                    // v1.2.6: outside a mission that packet is mostly a no-op — in the
                    // airbase also save the host's authoritative state and ask every
                    // guest to RELOAD the airbase from it (a real "resync" for a guest
                    // whose airbase/save drifted); at the menu just re-publish the
                    // session so guests follow back to the menu.
                    try
                    {
                        ForceSync.SendFull();
                        if (SessionSync.IsInAirbaseScene())
                        {
                            try { Singleton<SaveDataContainer>.Instance.Save(); } catch { }
                            SessionSync.PublishFromScene(true);
                            SetStatus("已发送全量同步（机库将重载）", 2.5f);
                        }
                        else if (!SessionSync.IsInMissionScene())
                        {
                            SessionSync.PublishFromScene();
                            SetStatus("已发送全量同步（会话）", 2.5f);
                        }
                        else
                        {
                            SetStatus("已发送全量同步", 2f);
                        }
                    }
                    catch (Exception e) { SetStatus("全量同步失败: " + e.Message, 3f); }
                }
                if (GUILayout.Button("关闭房间", _button, GUILayout.Height(26)))
                    StopHost();
                GUILayout.EndHorizontal();
            }
            else if (!guestConnected && !guestConnecting)
            {
                // ---- idle: create or join --------------------------------------
                if (GUILayout.Button("创建房间（我当房主）", _button, GUILayout.Height(32)))
                    StartHost();

                GUILayout.Space(8);
                GUILayout.Label("或者加入别人的房间：", _label);

                GUILayout.BeginHorizontal();
                GUILayout.Label("IP", _label, GUILayout.Width(24));
                _ipText = GUILayout.TextField(_ipText, 64, _textField, GUILayout.Height(24));
                if (GUILayout.Button("连接", _button, GUILayout.Width(70), GUILayout.Height(24)))
                    ConnectTo(_ipText);
                GUILayout.EndHorizontal();

                if (!string.IsNullOrEmpty(_lastIp.Value) && _lastIp.Value != _ipText)
                {
                    if (GUILayout.Button("上次联机：" + _lastIp.Value, _button, GUILayout.Height(22)))
                    {
                        _ipText = _lastIp.Value;
                        ConnectTo(_ipText);
                    }
                }
            }

            if (guestConnected || guestConnecting)
            {
                GUILayout.Label("主机：" + _guest.HostIp + ":" + _port.Value, _label);
                if (!guestConnected && GUILayout.Button("取消连接", _button, GUILayout.Height(24)))
                {
                    _guest.Disconnect();
                    ActionSync.ClearPendingActions();
                }
                if (guestConnected && GUILayout.Button("断开连接", _button, GUILayout.Height(24)))
                {
                    _guest.Disconnect();
                    ActionSync.ClearPendingActions();
                }
            }

            // ---- counters ------------------------------------------------------
            if (listening || guestConnected)
            {
                GUILayout.Space(6);
                GUILayout.Label("----------------------------------------", _dim);
                if (listening)
                {
                    GUILayout.Label("状态包 发出 " + _host.StatesSent + " · 指令 收到 " + CommandSync.Applied + " / 失败 " + CommandSync.Failed, _dim);
                    GUILayout.Label("操作同步 收到 " + ActionSync.Applied + " / 失败 " + ActionSync.Failed
                        + " · 点击 发出 " + CommandSync.Sent, _dim);
                    GUILayout.Label("乘员交互 发出 " + InteractionSync.Sent + " · 收到 " + InteractionSync.Applied
                        + " · 待重试 " + InteractionSync.PendingCount + " / 失败 " + InteractionSync.Failed, _dim);
                    GUILayout.Label("机库/组员 发出 " + ConfigSync.CrewSent + " · 收到 " + ConfigSync.CrewApplied
                        + " · 待处理 " + ConfigSync.DeferredCount + " / 失败 " + ConfigSync.CrewFailed, _dim);
                    GUILayout.Label("周期对账 发出 " + PeriodicSync.Sent + " · 收到 " + PeriodicSync.Applied
                        + " / 失败 " + PeriodicSync.Failures, _dim);
                    GUILayout.Label("远端弹药 炸弹 标记 " + OrdnanceSync.MarkedBombs + " · 抑制 " + OrdnanceSync.SuppressedBombs
                        + " · 火箭 抑制 " + OrdnanceSync.SuppressedRockets
                        + " · 待重放 " + ActionSync.PendingActionCount, _dim);
                    GUILayout.Label("战斗 伤害 收到 " + CombatSync.DmgIn + " · 结算 应用 " + CombatSync.WorldIn
                        + " · 标记 收到 " + CombatSync.TagIn + " · 航向 收到 " + CombatSync.NavIn, _dim);
                    // v1.3.14: fighter-hit routing (v1.3.10), target list incl. boats (v1.3.11), bomb load (v1.3.12)
                    GUILayout.Label("敌机 命中上报 " + CombatSync.FighterHitOut + " · 目标 列表 " + CombatSync.TargetListCount
                        + " · 弹舱配置 发出 " + ConfigSync.BombLoadSent, _dim);
                    GUILayout.Label("机体 受伤 发出 " + UnitSync.HullOut + " · 弹仓 收到 " + UnitSync.BombIn
                        + " · 炮塔 收到 " + UnitSync.GunIn, _dim);
                    GUILayout.Label("技能 激活 发出 " + AbilitySync.StartsOut + " · 收到 " + AbilitySync.StartsIn
                        + " · 对账 " + AbilitySync.StatesIn, _dim);
                }
                else
                {
                    GUILayout.Label("状态包 收到 " + _guest.StatesReceived + " / 应用 " + StateSync.Applied, _dim);
                    GUILayout.Label("指令 发出 " + CommandSync.Sent + " · 操作 发出 " + ActionSync.Sent
                        + " / 收到 " + ActionSync.Applied, _dim);
                    GUILayout.Label("乘员交互 发出 " + InteractionSync.Sent + " · 收到 " + InteractionSync.Applied
                        + " · 待重试 " + InteractionSync.PendingCount + " / 失败 " + InteractionSync.Failed, _dim);
                    GUILayout.Label("机库/组员 发出 " + ConfigSync.CrewSent + " · 收到 " + ConfigSync.CrewApplied
                        + " · 待处理 " + ConfigSync.DeferredCount + " / 失败 " + ConfigSync.CrewFailed, _dim);
                    GUILayout.Label("周期对账 收到 " + PeriodicSync.Applied + " / 失败 " + PeriodicSync.Failures, _dim);
                    GUILayout.Label("远端弹药 炸弹 标记 " + OrdnanceSync.MarkedBombs + " · 抑制 " + OrdnanceSync.SuppressedBombs
                        + " · 火箭 抑制 " + OrdnanceSync.SuppressedRockets
                        + " · 待重放 " + ActionSync.PendingActionCount, _dim);
                    GUILayout.Label("战斗 伤害 发出 " + CombatSync.DmgOut + " · 血量 应用 " + CombatSync.WorldIn
                        + " · 标记 发出 " + CombatSync.TagOut + " · 目标 " + CombatSync.ObjIn, _dim);
                    // v1.3.14: guest fighter-hit routing + target list + bomb load
                    GUILayout.Label("敌机 本机命中忽略 " + CombatSync.FighterHitDropped + " · 幽灵本地 " + CombatSync.FighterHitGhost
                        + " · 断流放行 " + CombatSync.FighterHitLocal + " · 目标 列表 " + CombatSync.TargetListCount
                        + " · 弹舱配置 收到 " + ConfigSync.BombLoadApplied, _dim);
                    GUILayout.Label("机体 受伤 应用 " + UnitSync.HullIn + " · 弹仓 应用 " + UnitSync.BombIn
                        + " · 炮塔 应用 " + UnitSync.GunIn, _dim);
                    GUILayout.Label("技能 激活 发出 " + AbilitySync.StartsOut + " · 收到 " + AbilitySync.StartsIn
                        + " · 对账 " + AbilitySync.StatesIn, _dim);
                }
                // v1.2.8: the current session state at a glance (field debugging)
                if (listening && _lastSessionPhase != 255)
                    GUILayout.Label("会话 主机 phase=" + _lastSessionPhase + " mode=" + _lastSessionMode
                        + " slot=" + _lastSessionSlot + " variant=" + (_lastSessionVariant ?? "")
                        + " ref=" + (SessionSync.MissionRef ?? ""), _dim);
                else if (guestConnected && SessionSync.GuestApplied > 0)
                    GUILayout.Label("会话 已应用 " + SessionSync.StateSummary(), _dim);

                GUILayout.Label("会话 去重 " + SessionSync.DuplicateIgnored
                    + " · 任务跟随跳过 " + SessionSync.MissionSkipped
                    + " · 暂停守护 " + PauseFix.GuardFixes, _dim);
            }

            // (v1.2.9: no vertical FlexibleSpace here — an auto-sized GUILayout.Window
            // has no spare height to distribute; a fixed spacer keeps the footer tight)
            GUILayout.Space(8);
            GUILayout.Label("最多 " + (NetHost.MaxClients + 1) + " 人：1 个房主 + "
                + NetHost.MaxClients + " 位加入者，共用同一架飞机。\n"
                + "房主选存档 → 所有人进同一机库 → 只有房主能开始任务。\n"
                + "各自视角/鼠标/选中组员独立；ESC 查看界面不暂停游戏。", _dim);

            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
        }

        /// <summary>Join a host and remember the address for next time.</summary>
        private void ConnectTo(string ip)
        {
            ip = (ip ?? "").Trim();
            if (ip.Length == 0) return;

            try
            {
                if (_lastIp.Value != ip)
                {
                    _lastIp.Value = ip;
                    try { Config.Save(); } catch { }
                }
            }
            catch { }

            _guest.Connect(ip, _port.Value);
            SetStatus("正在连接 " + ip + " …", 3f);
        }

        /// <summary>Host: detect scene/mode/slot changes and broadcast a session snapshot.</summary>
        private void PollAndPublishSession()
        {
            try
            {
                // v1.0.8: do not announce a new session state while the host's own
                // level load is still running. Publishing phase=2 mid-load made the
                // guest start its mission load while the host was still settling
                // (fade / BlockButtons / input state) — wait until the host is done.
                try
                {
                    if (Singleton<GameFlow>.Instance.IsLoading())
                        return;
                }
                catch { }

                string scene = "";
                try { scene = SceneManager.GetActiveScene().name; } catch { }

                // Skip transient/loading scenes: they would be misclassified as
                // "menu" and broadcast a bogus phase=0, yanking the guest back.
                if (SessionSync.IsTransientScene(scene))
                    return;

                byte phase = SessionSync.PHASE_MENU;
                if (scene.Contains("Mission")) phase = SessionSync.PHASE_MISSION;
                else if (scene.Contains("Airbase") || scene.Contains("Hangar")) phase = SessionSync.PHASE_AIRBASE;

                byte mode = SessionSync.MODE_STANDARD;
                try
                {
                    if (Singleton<GameFlow>.Instance.GetGameMode().UseEndlessDifficulty())
                        mode = SessionSync.MODE_ENDLESS;
                }
                catch { }

                int slot = -1;
                try { slot = Singleton<SaveDataContainer>.Instance.GetCurrentSlot(); } catch { }

                // v1.2.2: the endless pack (variant) is part of the session state too.
                string variant = SessionSync.EndlessVariantName();

                bool changed = scene != _lastSessionScene
                    || phase != _lastSessionPhase
                    || mode != _lastSessionMode
                    || slot != _lastSessionSlot
                    || variant != _lastSessionVariant;

                if (changed)
                {
                    _lastSessionScene = scene;
                    _lastSessionPhase = phase;
                    _lastSessionMode = mode;
                    _lastSessionSlot = slot;
                    _lastSessionVariant = variant;
                    SessionSync.PublishFromScene();
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("PollAndPublishSession failed: " + e.Message);
            }
        }

        /// <summary>
        /// v1.3.18: write a diagnostics report next to the plugin (BepInEx/CoopDiag.txt)
        /// so a tester can send one file instead of screenshots + log hunting.
        /// </summary>
        private void ExportDiagnostics()
        {
            try
            {
                string pluginDir = "";
                try { pluginDir = System.IO.Path.GetDirectoryName(typeof(CoopPlugin).Assembly.Location) ?? ""; } catch { }
                if (string.IsNullOrEmpty(pluginDir))
                {
                    SetStatus("导出诊断失败：找不到插件目录", 4f);
                    return;
                }
                string bepDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(pluginDir, ".."));
                string outPath = System.IO.Path.Combine(bepDir, "CoopDiag.txt");
                System.IO.File.WriteAllText(outPath, BuildDiagText(bepDir), new System.Text.UTF8Encoding(false));
                Log.LogInfo("Diagnostics written to " + outPath);
                SetStatus("诊断已写入 " + outPath, 5f);
            }
            catch (Exception e)
            {
                SetStatus("导出诊断失败: " + e.Message, 5f);
            }
        }

        private string BuildDiagText(string bepDir)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Bomber Crew Co-op 诊断报告");
            sb.AppendLine("version   : " + PluginVersion + " (protocol v" + NetIo.PROTOCOL_VERSION + ")");
            sb.AppendLine("time      : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("role      : " + (IsHost ? "HOST" : (IsGuest ? "GUEST" : "offline")));
            try
            {
                string scene = SceneManager.GetActiveScene().name;
                sb.AppendLine("scene     : " + scene + " (loading=" + SessionSync.IsLoading() + ")");
            }
            catch { }
            sb.AppendLine("listen    : " + (_host != null && _host.Listening) + " clients=" + (_host != null ? _host.ClientCount : -1)
                + " port=" + _port.Value);
            sb.AppendLine("guest     : connected=" + (_guest != null && _guest.Connected)
                + " connecting=" + (_guest != null && _guest.Connecting)
                + " id=" + (_guest != null ? _guest.ClientId : -1)
                + " host=" + (_guest != null ? _guest.HostIp : "")
                + " lastError=" + (_guest != null ? _guest.LastError : ""));
            sb.AppendLine("session   : host phase=" + _lastSessionPhase + " mode=" + _lastSessionMode
                + " slot=" + _lastSessionSlot + " variant=" + ((_lastSessionVariant ?? "").Replace("\0", ""))
                + " ref=" + (SessionSync.MissionRef ?? ""));
            try { sb.AppendLine("sessionNow: " + SessionSync.StateSummary()); } catch { }
            sb.AppendLine("sessionSt : hostSent=" + SessionSync.HostSent + " guestApplied=" + SessionSync.GuestApplied
                + " duplicateIgnored=" + SessionSync.DuplicateIgnored + " missionSkipped=" + SessionSync.MissionSkipped
                + " sceneWarn=" + (StateSync.LastSceneWarning ?? ""));
            sb.AppendLine("net       : statesSent=" + (_host != null ? _host.StatesSent : 0)
                + " statesDropped=" + (_host != null ? _host.StatesDropped : 0)
                + " statesReceived=" + (_guest != null ? _guest.StatesReceived : 0)
                + " stateApplied=" + StateSync.Applied);
            sb.AppendLine("command   : sent=" + CommandSync.Sent + " applied=" + CommandSync.Applied + " failed=" + CommandSync.Failed);
            sb.AppendLine("action    : sent=" + ActionSync.Sent + " applied=" + ActionSync.Applied + " failed=" + ActionSync.Failed
                + " pending=" + ActionSync.PendingActionCount + " fuelDir=" + ActionSync.FuelTransferDir);
            sb.AppendLine("interact  : sent=" + InteractionSync.Sent + " applied=" + InteractionSync.Applied
                + " failed=" + InteractionSync.Failed + " retried=" + InteractionSync.Retried + " pending=" + InteractionSync.PendingCount);
            sb.AppendLine("config    : sent=" + ConfigSync.Sent + " applied=" + ConfigSync.Applied + " failed=" + ConfigSync.Failed
                + " crewSent=" + ConfigSync.CrewSent + " crewApplied=" + ConfigSync.CrewApplied + " crewFailed=" + ConfigSync.CrewFailed
                + " crewDeferred=" + ConfigSync.CrewDeferred + " crewPending=" + ConfigSync.DeferredCount
                + " bombLoadSent=" + ConfigSync.BombLoadSent + " bombLoadApplied=" + ConfigSync.BombLoadApplied);
            sb.AppendLine("periodic  : sent=" + PeriodicSync.Sent + " applied=" + PeriodicSync.Applied + " failures=" + PeriodicSync.Failures);
            sb.AppendLine("ordnance  : markedBombs=" + OrdnanceSync.MarkedBombs + " suppressedBombs=" + OrdnanceSync.SuppressedBombs
                + " suppressedRockets=" + OrdnanceSync.SuppressedRockets);
            sb.AppendLine("combat    : dmgOut=" + CombatSync.DmgOut + " dmgIn=" + CombatSync.DmgIn + " worldIn=" + CombatSync.WorldIn
                + " tagOut=" + CombatSync.TagOut + " tagIn=" + CombatSync.TagIn + " navOut=" + CombatSync.NavOut
                + " navIn=" + CombatSync.NavIn + " objIn=" + CombatSync.ObjIn + " failures=" + CombatSync.Failures);
            sb.AppendLine("fighters  : hitOut(host)=" + CombatSync.FighterHitOut + " hitDropped(guest)=" + CombatSync.FighterHitDropped
                + " hitGhost=" + CombatSync.FighterHitGhost + " hitLocalFailOpen=" + CombatSync.FighterHitLocal
                + " targetList=" + CombatSync.TargetListCount);
            sb.AppendLine("unit      : hullOut=" + UnitSync.HullOut + " hullIn=" + UnitSync.HullIn + " bombIn=" + UnitSync.BombIn
                + " gunIn=" + UnitSync.GunIn + " failures=" + UnitSync.Failures
                + " sinceHostPacket=" + UnitSync.SinceHostPacket.ToString("0.00"));
            sb.AppendLine("ability   : startsOut=" + AbilitySync.StartsOut + " startsIn=" + AbilitySync.StartsIn
                + " statesIn=" + AbilitySync.StatesIn + " cancelOut=" + AbilitySync.CancelOut
                + " cancelIn=" + AbilitySync.CancelIn + " failures=" + AbilitySync.Failures);
            sb.AppendLine("pause     : guardFixes=" + PauseFix.GuardFixes);
            try
            {
                var logPath = System.IO.Path.Combine(bepDir, "LogOutput.log");
                if (System.IO.File.Exists(logPath))
                {
                    // v1.3.23: BepInEx keeps LogOutput.log open for WRITING while the
                    // game runs. File.ReadAllLines opens with FileShare.Read only, which
                    // is incompatible with that writer handle -> "Sharing violation on
                    // path ... LogOutput.log" (the old tail was ALWAYS missing in live
                    // diagnostics). Open with FileShare.ReadWrite so we can read the log
                    // while BepInEx is still appending to it.
                    var lines = new List<string>();
                    using (var fs = new System.IO.FileStream(logPath, System.IO.FileMode.Open,
                        System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    using (var reader = new System.IO.StreamReader(fs, System.Text.Encoding.UTF8, true))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null) lines.Add(line);
                    }
                    int from = Math.Max(0, lines.Count - 120);
                    sb.AppendLine();
                    sb.AppendLine("---- LogOutput.log (last " + (lines.Count - from) + " of " + lines.Count + " lines) ----");
                    for (int i = from; i < lines.Count; i++) sb.AppendLine(lines[i]);
                }
            }
            catch (Exception e) { sb.AppendLine("(log tail unavailable: " + e.Message + ")"); }
            return sb.ToString();
        }

        private void OnLevelWasLoaded(int level)
        {
            StateSync.LastSceneWarning = "";
            // New scene: every object binding cached for the old mission is gone.
            ActionSync.ResetSceneState();
            // Old-mission interaction retries are dropped only once we are back in a
            // stable non-mission scene; an order that arrived while the guest was
            // still loading the mission must survive the RepoolingScene load.
            try
            {
                string loadedScene = SceneManager.GetActiveScene().name;
                if (!SessionSync.IsTransientScene(loadedScene) && !loadedScene.Contains("Mission"))
                {
                    InteractionSync.Reset();
                    // v1.1.3: semantic actions queued for a bomber that never spawned
                    // in the old mission must not fire in the next one.
                    ActionSync.ClearPendingActions();
                }
            }
            catch { }
            CombatSync.ResetCache();
            // Host: publish immediately, but ONLY if the session state really
            // changed. v1.0.0 forced the change detector here, which emitted a
            // redundant phase=2 snapshot on every intermediate scene load and
            // restarted the guest's level load chain.
            try
            {
                if (IsHost) PollAndPublishSession();
            }
            catch { }
        }
    }
}
