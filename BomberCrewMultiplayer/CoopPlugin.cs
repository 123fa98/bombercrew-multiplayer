using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BomberCrewCommon;
using Coop.Net;
using Coop.Steam;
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
        public const string PluginVersion = "1.6.0";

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
        private ConfigEntry<string> _language;
        private bool _langLogged;
        private bool _langSteamReady;

        private CoopHost _host;
        private CoopGuest _guest;

        // v1.4.0: Steam invite fallback. If the Steam P2P handshake does not come
        // up within ~10 s, try TCP on the host IPs advertised in the lobby data.
        private string[] _steamFallbackIps;
        private int _steamFallbackPort;
        private float _steamFallbackUntil;
        private bool _steamFallbackTried;
        private float _lastSteamErrorLog;

        private float _stateTimer;
        private bool _menuOpen = true;
        private string _ipText = "";
        private string _status = "";
        private float _statusUntil;
        private bool _stylesReady;
        private bool _showDiag;
        // v1.6.0: DLC / GameMode diagnostics (logged once per change, shown in CoopDiag.txt)
        private float _dlcNextTick;
        private string _dlcLogged = "";
        private string _modeLogged = "";
        private Rect _windowRect = new Rect(20f, 20f, 450f, 520f);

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

        /// <summary>v1.4.0: TCP port we host on (also published in the Steam lobby data).</summary>
        public int Port
        {
            get { return _port != null ? _port.Value : NetHost.DefaultPort; }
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
            // v1.5.0: multi-language F8 panel / toasts: auto (follow Steam & Windows) | zh | en
            _language = Config.Bind("UI", "Language", Loc.Auto, "UI language: auto (follow Steam & Windows) | zh | en");
            _ipText = _lastIp.Value;
            ApplyLanguage();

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

            _host = new CoopHost();
            _guest = new CoopGuest();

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
                DlcDiagTick();
                if (Input.GetKeyDown(KeyCode.F8)) _menuOpen = !_menuOpen;

                // v1.4.0: Steam lobby / invite / Steam P2P transport (coexists with TCP).
                MarkStep("update:steam");
                SteamTick();
                MarkStep("update:steamDone");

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
                        try { SteamLobby.LeaveJoinedLobby(); } catch { }
                        try { FighterSync.ResetOnDisconnect(); } catch { }
                        _steamFallbackIps = null;
                    }
                    _wasGuestConnected = guestNow;
                }

                // v1.5.0: don't overwrite a fresher, more specific status (e.g. "房主已关闭
                // Steam 房间" / "房主的游戏版本不同") with the generic transport error.
                if (_guest != null && !_guest.Connected && !_guest.Connecting && !string.IsNullOrEmpty(_guest.LastError)
                    && Time.realtimeSinceStartup >= _statusUntil)
                    SetStatus(Loc.F("连接失败: {0}", _guest.LastError), 3f);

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

        /// <summary>v1.6.0: after every Update/FixedUpdate — drive the guest's mirrored
        /// enemy aircraft from the host's roster and hide locally spawned fighters.</summary>
        private void LateUpdate()
        {
            try { FighterSync.LateTick(); } catch { }
        }

        // ------------------------------------------------------------------
        // v1.6.0: DLC / GameMode diagnostics
        // ------------------------------------------------------------------

        /// <summary>Installed DLC bundle names as the game sees them, e.g.
        /// "dlcmissionpack01,dlcmissionpack02,dlcskinpack01,..." (for logs / diag).</summary>
        private static string DlcInstalledList()
        {
            try
            {
                var dlc = Singleton<DLCManager>.Instance;
                if (dlc == null) return "(?)";
                var list = dlc.GetCurrentInstalledDLCs();
                if (list == null || list.Count == 0) return "(none)";
                return string.Join(",", list.ToArray());
            }
            catch { return "(err)"; }
        }

        private static string CurrentGameModeInfo()
        {
            try
            {
                var gf = Singleton<GameFlow>.Instance;
                var gm = gf != null ? gf.GetGameMode() : null;
                if (gm == null) return "(none)";
                return gm.name + " prefix=" + gm.GetSaveDataPrefix() + " endless=" + gm.UseEndlessDifficulty();
            }
            catch { return "(err)"; }
        }

        private static string LastDlcSelected()
        {
            try
            {
                var sd = Singleton<SaveDataContainer>.Instance;
                var d = sd != null ? sd.Get() : null;
                if (d == null) return "";
                return d.GetLastDLCCampaignSelected() ?? "";
            }
            catch { return ""; }
        }

        private void DlcDiagTick()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _dlcNextTick) return;
                _dlcNextTick = now + 2f;
                string dlcs = DlcInstalledList();
                if (dlcs != _dlcLogged && dlcs != "(?)" && dlcs != "(err)")
                {
                    _dlcLogged = dlcs;
                    Log.LogInfo("DLC installed: " + dlcs);
                }
                string mode = CurrentGameModeInfo();
                if (mode != _modeLogged && mode != "(none)" && mode != "(err)")
                {
                    _modeLogged = mode;
                    Log.LogInfo("GameMode: " + mode);
                }
            }
            catch { }
        }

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
            // v1.4.0: if Steam is up, also bring up the Steam P2P host + friends-only
            // lobby so the room accepts BOTH TCP (LAN/IP) and Steam-invited guests.
            if (SteamLobby.SteamReady)
            {
                try { if (!_host.Steam.Running) _host.Steam.Start(); } catch (Exception e) { Log.LogWarning("Steam host start failed: " + e.Message); }
                try { SteamLobby.EnsureHostLobby(); } catch { }
            }
            SetStatus(Loc.F("房间已创建，最多 {0} 人（房主 + {1} 位加入者）",
                NetHost.MaxClients + 1, NetHost.MaxClients), 4f);
        }

        private void StopHost()
        {
            _pendingJoinSnapshots.Clear();
            if (_host != null) _host.Stop();
            try { SteamLobby.LeaveHostLobby(); } catch { }
            SetStatus(Loc.T("房间已关闭"), 2f);
        }

        // ------------------------------------------------------------------
        // v1.4.0: Steam invite / Steam P2P
        // ------------------------------------------------------------------

        /// <summary>
        /// Runs every frame from Update: Steam readiness, lobby callbacks, the Steam
        /// P2P pumps, accepted-invite handling and the TCP fallback.
        /// Everything inside is guarded: when Steam is unavailable (game launched
        /// outside Steam) this is just a cheap no-op and TCP/LAN play is untouched.
        /// </summary>
        private void SteamTick()
        {
            try
            {
                SteamLobby.Tick();
                // v1.5.0: Steam just became ready -> auto language may follow Steam's game language.
                if (SteamLobby.SteamReady != _langSteamReady)
                {
                    _langSteamReady = SteamLobby.SteamReady;
                    ApplyLanguage();
                }
                if (_host != null) _host.Pump();
                if (_guest != null) _guest.Pump();

                // Host: Steam became ready after we started hosting (or the Steam
                // host/lobby was not created yet) -> bring it up now.
                if (IsHost && SteamLobby.SteamReady && !_host.Steam.Running)
                {
                    try { _host.Steam.Start(); } catch (Exception e) { Log.LogWarning("Steam host start failed: " + e.Message); }
                }
                if (IsHost && SteamLobby.SteamReady && _host.Steam.Running)
                {
                    if (SteamLobby.HostLobbyId == 0 && !SteamLobby.Creating) SteamLobby.EnsureHostLobby();
                }

                // Guest: an accepted Steam invite (overlay callback, or "+connect_lobby").
                if (SteamLobby.JoinRequestPending)
                {
                    SteamLobby.JoinRequestPending = false;
                    ulong lobbyId = SteamLobby.JoinRequestLobbyId;
                    if (IsHost)
                        SetStatus(Loc.T("你正在当房主，不能同时接受 Steam 邀请"), 3f);
                    else if (_guest.Connected || _guest.Connecting)
                        SetStatus(Loc.T("已经连上（或正在连接）房主，忽略 Steam 邀请"), 3f);
                    else
                    {
                        SteamLobby.JoinLobby(lobbyId);
                        SetStatus(Loc.T("正在接受 Steam 邀请…"), 3f);
                    }
                }

                if (SteamLobby.LobbyEntered)
                {
                    SteamLobby.LobbyEntered = false;
                    HandleSteamLobbyEntered();
                }

                // v1.5.0 (ref. BomberCrewMP SteamFlight.Refresh): lobby liveness.
                // Host: our lobby vanished on Steam -> it is being re-created for the
                // still-running room (the TCP / Steam P2P connections are unaffected).
                if (SteamLobby.HostLobbyLost)
                {
                    SteamLobby.HostLobbyLost = false;
                    if (IsHost)
                    {
                        Log.LogInfo("Steam lobby was lost — re-creating it for the running room");
                        SetStatus(Loc.T("Steam 房间失效，正在自动重建…"), 3f);
                    }
                }
                // Guest: the host is no longer the lobby owner.
                if (SteamLobby.HostLeftLobby)
                {
                    SteamLobby.HostLeftLobby = false;
                    if (_guest.Steam.Connected)
                    {
                        // The Steam P2P link itself is still up: the lobby is only used
                        // to meet, so keep playing and just drop the stale membership.
                        Log.LogInfo("Steam lobby: host left the lobby, Steam P2P link still up — staying connected");
                        SteamLobby.LeaveJoinedLobby();
                    }
                    else if (_guest.Steam.Connecting)
                    {
                        Log.LogInfo("Steam lobby: host left while we were still connecting — aborting");
                        SetStatus(Loc.T("房主已关闭 Steam 房间"), 4f);
                        DisconnectGuest();
                    }
                    else if (SteamLobby.JoinedLobbyId != 0)
                    {
                        // Not connected through Steam (e.g. already on the TCP fallback):
                        // only the lobby bookkeeping is stale.
                        SteamLobby.LeaveJoinedLobby();
                    }
                }

                TickSteamFallback();
            }
            catch (Exception e)
            {
                if (Time.realtimeSinceStartup - _lastSteamErrorLog > 10f)
                {
                    _lastSteamErrorLog = Time.realtimeSinceStartup;
                    Log.LogWarning("Steam tick failed: " + e.Message);
                }
            }
        }

        private void HandleSteamLobbyEntered()
        {
            string ver = SteamLobby.EnteredVersion ?? "";
            if (!string.IsNullOrEmpty(ver) && ver != PluginVersion)
            {
                Log.LogWarning("Steam invite: version mismatch (host " + ver + ", me " + PluginVersion + ")");
                SetStatus(Loc.F("Steam 邀请的房主版本是 v{0}，你是 v{1}，请双方用同一版本", ver, PluginVersion), 5f);
                SteamLobby.LeaveJoinedLobby();
                return;
            }
            // v1.5.0 (ref. BomberCrewMP: lobby version = protocol + game build id):
            // same plugin version but a different Bomber Crew build -> reject early.
            string build = SteamLobby.EnteredBuild ?? "";
            if (!string.IsNullOrEmpty(build) && SteamLobby.GameBuildId > 0 && build != SteamLobby.GameBuildId.ToString())
            {
                Log.LogWarning("Steam invite: game build mismatch (host " + build + ", me " + SteamLobby.GameBuildId + ")");
                SetStatus(Loc.F("房主的游戏版本（build {0}）与你的（build {1}）不同，请双方更新到同一游戏版本",
                    build, SteamLobby.GameBuildId), 5f);
                SteamLobby.LeaveJoinedLobby();
                return;
            }
            ulong hostId;
            ulong.TryParse(SteamLobby.EnteredHostSteamId ?? "", out hostId);
            if (hostId == 0)
            {
                SetStatus(Loc.T("Steam 邀请信息无效（没有房主 SteamID）"), 4f);
                SteamLobby.LeaveJoinedLobby();
                return;
            }

            // Fallback data: the host's advertised IPs + port, used only if the
            // Steam P2P handshake does not come up within ~10 s.
            string[] ips = (SteamLobby.EnteredIps ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            _steamFallbackIps = ips.Length > 0 ? ips : null;
            _steamFallbackPort = SteamLobby.EnteredPort > 0 ? SteamLobby.EnteredPort : _port.Value;
            _steamFallbackUntil = Time.realtimeSinceStartup + 10f;
            _steamFallbackTried = false;

            _guest.ConnectSteam(hostId);
            SetStatus(Loc.T("已接受 Steam 邀请，正在通过 Steam 连接房主…"), 3f);
        }

        private void TickSteamFallback()
        {
            if (_steamFallbackIps == null) return;
            if (_guest.Connected)
            {
                _steamFallbackIps = null;
                return;
            }
            if (_guest.Connecting) return;       // Steam P2P still trying (or TCP fallback in flight)
            if (!_steamFallbackTried && _steamFallbackIps.Length > 0 && Time.realtimeSinceStartup < _steamFallbackUntil)
            {
                _steamFallbackTried = true;
                for (int i = 0; i < _steamFallbackIps.Length; i++)
                {
                    string ip = _steamFallbackIps[i].Trim();
                    if (ip.Length == 0) continue;
                    Log.LogInfo("Steam P2P did not connect — falling back to TCP " + ip + ":" + _steamFallbackPort);
                    _guest.Connect(ip, _steamFallbackPort);
                    SetStatus(Loc.F("Steam 直连失败，改用局域网/IP 连接 {0} …", ip), 3f);
                    break;
                }
                _steamFallbackIps = null;
                return;
            }
            _steamFallbackIps = null;
            SetStatus(Loc.F("Steam 邀请连接失败: {0}", _guest.LastError), 5f);
        }

        /// <summary>Disconnect the guest (either transport) and clean up the Steam lobby.</summary>
        private void DisconnectGuest()
        {
            _guest.Disconnect();
            // v1.5.0: a user-initiated disconnect must not leave a stale "连接失败: …"
            // error behind (the panel shows LastError whenever the guest is idle).
            try { _guest.Steam.LastError = ""; } catch { }
            try { _guest.Tcp.LastError = ""; } catch { }
            ActionSync.ClearPendingActions();
            _steamFallbackIps = null;
            try { SteamLobby.LeaveJoinedLobby(); } catch { }
        }

        private void SetStatus(string msg, float seconds)
        {
            _status = msg;
            _statusUntil = Time.realtimeSinceStartup + seconds;
        }

        /// <summary>
        /// v1.5.0: resolve the UI language from [UI] Language (auto / zh / en).
        /// auto follows Steam's language for Bomber Crew once Steam is ready, and
        /// falls back to the Windows UI language before that.
        /// </summary>
        private void ApplyLanguage()
        {
            string pref = _language != null ? _language.Value : Loc.Auto;
            string os = "";
            try { os = System.Globalization.CultureInfo.CurrentUICulture.Name; } catch { }
            string lang = Loc.Resolve(pref, Loc.SteamLanguage, os);
            bool changed = lang != Loc.Lang;
            Loc.Lang = lang;
            if (changed || !_langLogged)
            {
                _langLogged = true;
                Log.LogInfo("UI language: " + lang + " (pref=" + pref + ", steam=" + Loc.SteamLanguage + ", os=" + os + ")");
            }
        }

        // ------------------------------------------------------------------
        // UI
        // ------------------------------------------------------------------

        // ==================================================================
        // v1.4.1: F8 panel — dark rounded theme (amber accent, pills, chips)
        // ==================================================================

        private static Color HexColor(int rgb, float a)
        {
            return new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, a);
        }

        /// <summary>Rounded-rectangle texture for 9-slice GUIStyles (anti-aliased edge).</summary>
        private static Texture2D MakeRoundedTex(int size, float radius, Color fill, Color border, float borderWidth)
        {
            return MakeRoundedGradTex(size, radius, fill, fill, border, borderWidth);
        }

        /// <summary>Rounded rectangle with a vertical gradient (top -> bottom).</summary>
        private static Texture2D MakeRoundedGradTex(int size, float radius, Color top, Color bottom, Color border, float borderWidth)
        {
            var tex = new Texture2D(size, size, TextureFormat.ARGB32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var px = new Color[size * size];
            float half = size * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Max(0f, Mathf.Abs(x + 0.5f - half) - (half - radius));
                    float dy = Mathf.Max(0f, Mathf.Abs(y + 0.5f - half) - (half - radius));
                    float d = radius - Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(d + 0.5f);
                    Color c = Color.Lerp(bottom, top, y / (float)(size - 1));
                    if (borderWidth > 0f && d < borderWidth) c = border;
                    c.a *= a;
                    px[y * size + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeSolidTex(Color c)
        {
            var tex = new Texture2D(1, 1, TextureFormat.ARGB32, false);
            tex.SetPixel(0, 0, c);
            tex.Apply();
            return tex;
        }

        private static GUIStyle MakeButtonStyle(Font f, Texture2D normal, Texture2D hover, Texture2D active,
            Color text, int fontSize, bool bold)
        {
            var s = new GUIStyle(GUI.skin.button);
            s.font = f;
            s.fontSize = fontSize;
            s.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            s.alignment = TextAnchor.MiddleCenter;
            s.border = new RectOffset(12, 12, 12, 12);
            s.padding = new RectOffset(10, 10, 4, 4);
            s.margin = new RectOffset(0, 0, 0, 0);
            s.normal.background = normal; s.normal.textColor = text;
            s.hover.background = hover; s.hover.textColor = text;
            s.active.background = active; s.active.textColor = text;
            s.focused.background = normal; s.focused.textColor = text;
            s.onNormal.background = active; s.onNormal.textColor = text;
            s.onHover.background = hover; s.onHover.textColor = text;
            s.onActive.background = active; s.onActive.textColor = text;
            s.wordWrap = false;
            return s;
        }

        private static GUIStyle MakePillStyle(Font f, Texture2D tex, Color text, int fontSize)
        {
            var s = new GUIStyle(GUI.skin.box);
            s.font = f;
            s.fontSize = fontSize;
            s.fontStyle = FontStyle.Bold;
            s.alignment = TextAnchor.MiddleCenter;
            s.border = new RectOffset(12, 12, 12, 12);
            s.padding = new RectOffset(10, 10, 2, 3);
            s.margin = new RectOffset(0, 0, 0, 0);
            s.normal.background = tex;
            s.normal.textColor = text;
            s.hover.background = tex;
            s.hover.textColor = text;
            s.wordWrap = false;
            return s;
        }

        private Texture2D _texWin, _texCard, _texDiv, _texToast, _texShadow, _texAccent;
        private GUIStyle _sWindow, _sLabel, _sTitle, _sH2, _sSub, _sBy, _sSmall, _sDim, _sOk, _sWarn, _sErr;
        private GUIStyle _sBtn, _sBtnPrimary, _sBtnDanger, _sBtnGhost, _sBtnSmall, _sField, _sCard, _sToast, _sDivider, _sAccentBar;
        private GUIStyle _sPillOk, _sPillWarn, _sPillDim, _sTag, _sTagOk, _sTagWarn, _sTagDim, _sRow, _sAddr, _sShadow;
        private float _winH;

        private void PrepareStyles()
        {
            if (_stylesReady) return;
            _stylesReady = true;

            Font f = null;
            try { f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 14); } catch { }

            Color cText = HexColor(0xe9edf4, 1f);
            Color cDim = HexColor(0x93a0b4, 1f);
            Color cOk = HexColor(0x6fe08a, 1f);
            Color cWarn = HexColor(0xffd166, 1f);
            Color cErr = HexColor(0xff8a8a, 1f);
            Color cAccent = HexColor(0xe9a13a, 1f);

            // ---- textures (24x24, 9-slice border 12) --------------------------
            _texWin = MakeRoundedGradTex(24, 10f, HexColor(0x1a2231, 0.995f), HexColor(0x0c1017, 0.995f),
                HexColor(0x36445e, 1f), 1.3f);
            _texCard = MakeRoundedTex(24, 10f, HexColor(0x171e2b, 0.95f), HexColor(0x27324a, 1f), 1.2f);
            _texDiv = MakeSolidTex(HexColor(0x2a3446, 0.95f));
            _texAccent = MakeSolidTex(HexColor(0xe9a13a, 0.85f));
            _texShadow = MakeRoundedTex(24, 10f, new Color(0f, 0f, 0f, 0.32f), new Color(0f, 0f, 0f, 0f), 0f);
            _texToast = MakeRoundedTex(24, 10f, HexColor(0x1c2434, 0.97f), HexColor(0x3d4d6a, 1f), 1.2f);

            Texture2D btn = MakeRoundedTex(24, 8f, HexColor(0x243044, 1f), HexColor(0x364763, 1f), 1.2f);
            Texture2D btnH = MakeRoundedTex(24, 8f, HexColor(0x2f3f59, 1f), HexColor(0x4b6389, 1f), 1.2f);
            Texture2D btnA = MakeRoundedTex(24, 8f, HexColor(0x3a4d6d, 1f), HexColor(0x5a76a4, 1f), 1.2f);
            Texture2D pri = MakeRoundedTex(24, 8f, cAccent, HexColor(0xc9832a, 1f), 1.2f);
            Texture2D priH = MakeRoundedTex(24, 8f, HexColor(0xf5b04a, 1f), HexColor(0xd99a35, 1f), 1.2f);
            Texture2D priA = MakeRoundedTex(24, 8f, HexColor(0xd18d2c, 1f), HexColor(0xb87a22, 1f), 1.2f);
            Texture2D dng = MakeRoundedTex(24, 8f, HexColor(0x3b2328, 1f), HexColor(0x5a333c, 1f), 1.2f);
            Texture2D dngH = MakeRoundedTex(24, 8f, HexColor(0x552d35, 1f), HexColor(0x7c404b, 1f), 1.2f);
            Texture2D dngA = MakeRoundedTex(24, 8f, HexColor(0x6b3741, 1f), HexColor(0x8c4a56, 1f), 1.2f);
            Texture2D fld = MakeRoundedTex(24, 8f, HexColor(0x0c1119, 1f), HexColor(0x2f3c52, 1f), 1.2f);
            Texture2D ghost = MakeRoundedTex(24, 8f, new Color(0f, 0f, 0f, 0f), new Color(0f, 0f, 0f, 0f), 0f);

            Texture2D pillOk = MakeRoundedTex(24, 12f, HexColor(0x16352a, 1f), HexColor(0x2c6b4e, 1f), 1.2f);
            Texture2D pillWarn = MakeRoundedTex(24, 12f, HexColor(0x3a3116, 1f), HexColor(0x6b5a2a, 1f), 1.2f);
            Texture2D pillDim = MakeRoundedTex(24, 12f, HexColor(0x1d2635, 1f), HexColor(0x34425a, 1f), 1.2f);
            Texture2D tagTex = MakeRoundedTex(24, 8f, HexColor(0x1a2334, 1f), HexColor(0x2e3c55, 1f), 1.2f);
            Texture2D tagOk = MakeRoundedTex(24, 8f, HexColor(0x16352a, 1f), HexColor(0x2c6b4e, 1f), 1.2f);
            Texture2D rowTex = MakeRoundedTex(24, 8f, HexColor(0x151c29, 0.95f), HexColor(0x263146, 1f), 1.2f);

            // ---- text styles --------------------------------------------------
            _sLabel = new GUIStyle(GUI.skin.label);
            _sLabel.font = f; _sLabel.fontSize = 14; _sLabel.normal.textColor = cText;
            _sLabel.wordWrap = false;
            _sLabel.margin = new RectOffset(0, 0, 0, 0);
            _sLabel.padding = new RectOffset(0, 0, 0, 0);

            _sTitle = new GUIStyle(_sLabel);
            _sTitle.fontSize = 19; _sTitle.fontStyle = FontStyle.Bold;

            _sH2 = new GUIStyle(_sLabel);
            _sH2.fontSize = 12; _sH2.fontStyle = FontStyle.Bold; _sH2.normal.textColor = HexColor(0xb9c6d8, 1f);

            _sSub = new GUIStyle(_sLabel);
            _sSub.fontSize = 12; _sSub.normal.textColor = cDim;

            _sBy = new GUIStyle(_sLabel);
            _sBy.fontSize = 12; _sBy.fontStyle = FontStyle.Bold; _sBy.normal.textColor = cAccent;

            _sSmall = new GUIStyle(_sLabel);
            _sSmall.fontSize = 11; _sSmall.normal.textColor = cDim;

            _sDim = new GUIStyle(_sLabel);
            _sDim.fontSize = 12; _sDim.normal.textColor = cDim; _sDim.wordWrap = true;

            _sOk = new GUIStyle(_sLabel);
            _sOk.fontSize = 15; _sOk.fontStyle = FontStyle.Bold; _sOk.normal.textColor = cOk;

            _sWarn = new GUIStyle(_sLabel);
            _sWarn.fontSize = 15; _sWarn.fontStyle = FontStyle.Bold; _sWarn.normal.textColor = cWarn;

            _sErr = new GUIStyle(_sLabel);
            _sErr.fontSize = 13; _sErr.normal.textColor = cErr;

            _sCard = new GUIStyle(GUI.skin.box);
            _sCard.font = f; _sCard.fontSize = 13; _sCard.normal.textColor = cText;
            _sCard.normal.background = _texCard;
            _sCard.border = new RectOffset(12, 12, 12, 12);
            _sCard.padding = new RectOffset(12, 12, 10, 10);
            _sCard.margin = new RectOffset(0, 0, 0, 0);

            _sBtn = MakeButtonStyle(f, btn, btnH, btnA, cText, 13, false);
            _sBtnPrimary = MakeButtonStyle(f, pri, priH, priA, HexColor(0x1c1305, 1f), 14, true);
            _sBtnDanger = MakeButtonStyle(f, dng, dngH, dngA, HexColor(0xffb9b9, 1f), 13, false);
            _sBtnGhost = MakeButtonStyle(f, ghost, btnH, btnA, cDim, 16, false);
            // v1.5.0: tiny button for the header language toggle (EN / 中文)
            _sBtnSmall = MakeButtonStyle(f, btn, btnH, btnA, cText, 11, false);
            _sBtnSmall.padding = new RectOffset(6, 6, 2, 2);

            _sPillOk = MakePillStyle(f, pillOk, HexColor(0x8eeaa9, 1f), 13);
            _sPillWarn = MakePillStyle(f, pillWarn, HexColor(0xffd166, 1f), 13);
            _sPillDim = MakePillStyle(f, pillDim, HexColor(0xa9b6c9, 1f), 13);
            _sTag = MakePillStyle(f, tagTex, HexColor(0xaebdd2, 1f), 11);
            _sTagOk = MakePillStyle(f, tagOk, HexColor(0x8eeaa9, 1f), 11);
            _sTagWarn = MakePillStyle(f, pillWarn, HexColor(0xffd166, 1f), 11);
            _sTagDim = MakePillStyle(f, tagTex, HexColor(0x7d8a9e, 1f), 11);

            _sRow = new GUIStyle(GUI.skin.box);
            _sRow.font = f; _sRow.fontSize = 12; _sRow.normal.textColor = cText;
            _sRow.normal.background = rowTex;
            _sRow.border = new RectOffset(12, 12, 12, 12);
            _sRow.padding = new RectOffset(10, 10, 5, 5);
            _sRow.margin = new RectOffset(0, 0, 0, 0);
            _sRow.alignment = TextAnchor.MiddleLeft;

            _sAddr = new GUIStyle(GUI.skin.box);
            _sAddr.font = f; _sAddr.fontSize = 14; _sAddr.normal.textColor = cText;
            _sAddr.normal.background = fld;
            _sAddr.border = new RectOffset(12, 12, 12, 12);
            _sAddr.padding = new RectOffset(10, 10, 4, 4);
            _sAddr.margin = new RectOffset(0, 0, 0, 0);
            _sAddr.alignment = TextAnchor.MiddleLeft;

            _sField = new GUIStyle(GUI.skin.textField);
            _sField.font = f; _sField.fontSize = 14;
            _sField.normal.background = fld;
            _sField.focused.background = fld;
            _sField.hover.background = fld;
            _sField.normal.textColor = cText;
            _sField.focused.textColor = cText;
            _sField.border = new RectOffset(12, 12, 12, 12);
            _sField.padding = new RectOffset(10, 10, 6, 6);
            _sField.margin = new RectOffset(0, 0, 0, 0);

            _sDivider = new GUIStyle();
            _sDivider.normal.background = _texDiv;
            _sDivider.margin = new RectOffset(0, 0, 6, 6);

            _sAccentBar = new GUIStyle();
            _sAccentBar.normal.background = _texAccent;
            _sAccentBar.margin = new RectOffset(0, 0, 0, 0);

            _sShadow = new GUIStyle();
            _sShadow.normal.background = _texShadow;
            _sShadow.border = new RectOffset(12, 12, 12, 12);
            _sShadow.margin = new RectOffset(0, 0, 0, 0);

            _sWindow = new GUIStyle(GUI.skin.window);
            _sWindow.font = f; _sWindow.fontSize = 16; _sWindow.fontStyle = FontStyle.Bold;
            _sWindow.normal.background = _texWin;
            _sWindow.normal.textColor = cText;
            // A focused/active window is drawn with the "on*" states — without
            // these it falls back to Unity's default translucent gray window skin.
            _sWindow.onNormal.background = _texWin; _sWindow.onNormal.textColor = cText;
            _sWindow.onHover.background = _texWin; _sWindow.onHover.textColor = cText;
            _sWindow.onActive.background = _texWin; _sWindow.onActive.textColor = cText;
            _sWindow.focused.background = _texWin; _sWindow.focused.textColor = cText;
            _sWindow.hover.background = _texWin; _sWindow.hover.textColor = cText;
            _sWindow.active.background = _texWin; _sWindow.active.textColor = cText;
            _sWindow.border = new RectOffset(14, 14, 14, 14);
            _sWindow.padding = new RectOffset(16, 16, 14, 14);
            _sWindow.margin = new RectOffset(0, 0, 0, 0);
            _sWindow.alignment = TextAnchor.MiddleLeft;

            _sToast = new GUIStyle(GUI.skin.box);
            _sToast.font = f; _sToast.fontSize = 13;
            _sToast.normal.background = _texToast;
            _sToast.normal.textColor = cText;
            _sToast.border = new RectOffset(12, 12, 12, 12);
            _sToast.padding = new RectOffset(14, 14, 8, 8);
            _sToast.alignment = TextAnchor.MiddleLeft;
        }

        private void OnGUI()
        {
            PrepareStyles();

            if (_menuOpen)
            {
                // soft drop shadow from last frame's measured size
                if (_winH > 0f)
                    GUI.Box(new Rect(_windowRect.x + 4f, _windowRect.y + 6f, _windowRect.width, _winH),
                        GUIContent.none, _sShadow);
                // height 1 each frame -> GUILayout.Window auto-fits the card to its content
                Rect r = _windowRect;
                r.height = 1f;
                _windowRect = GUILayout.Window(0xBC0F, r, DrawWindow, "", _sWindow);
                _winH = _windowRect.height;
                // keep the window on screen if the content got tall
                if (_windowRect.y + _windowRect.height > Screen.height)
                    _windowRect.y = Mathf.Max(0f, Screen.height - _windowRect.height);
                if (_windowRect.x + _windowRect.width > Screen.width)
                    _windowRect.x = Mathf.Max(0f, Screen.width - _windowRect.width);
            }

            if (!string.IsNullOrEmpty(_status) && Time.realtimeSinceStartup < _statusUntil)
            {
                // v1.5.0: draw the toast right under the F8 card (known IMGUI coordinates)
                // instead of Screen.height - 46 — on this build the bottom-of-screen
                // coordinates were outside the visible window, so the toast never showed.
                if (_menuOpen && _winH > 0f)
                {
                    float w = Mathf.Min(620f, Mathf.Max(260f, _windowRect.width));
                    GUI.Box(new Rect(_windowRect.x, _windowRect.y + _winH + 8f, w, 34f), _status, _sToast);
                }
                else
                {
                    float w = Mathf.Min(620f, Screen.width - 24f);
                    GUI.Box(new Rect(12f, Screen.height - 46f, w, 34f), _status, _sToast);
                }
            }
        }

        private void Divider()
        {
            GUILayout.Box(GUIContent.none, _sDivider, GUILayout.Height(1), GUILayout.ExpandWidth(true));
        }

        private static void Tag(string text, GUIStyle style, float height)
        {
            float w = style.CalcSize(new GUIContent(text)).x + style.padding.left + style.padding.right;
            GUILayout.Box(text, style, GUILayout.Width(w), GUILayout.Height(height));
        }

        private void SectionHeader(string title, string hint)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(title, _sH2);
            if (!string.IsNullOrEmpty(hint))
            {
                GUILayout.Space(6);
                GUILayout.Label(hint, _sSmall);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private void DrawWindow(int id)
        {
            bool listening = _host != null && _host.Listening;
            bool guestConnected = _guest != null && _guest.Connected;
            bool guestConnecting = _guest != null && _guest.Connecting;

            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }

            GUILayout.BeginVertical();

            // ---- header --------------------------------------------------------
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("BOMBER CREW 联机"), _sTitle);
            GUILayout.Space(8);
            Tag("v" + PluginVersion, _sTag, 20f);
            GUILayout.FlexibleSpace();
            // v1.5.0: language toggle 中文 <-> English (persisted as [UI] Language)
            if (GUILayout.Button(Loc.IsEn ? "中文" : "EN", _sBtnSmall, GUILayout.Width(40), GUILayout.Height(22)))
            {
                string next = Loc.IsEn ? Loc.Zh : Loc.En;
                Loc.Lang = next;
                try { _language.Value = next; Config.Save(); } catch { }
                Log.LogInfo("UI language: " + next + " (manual)");
            }
            GUILayout.Space(2);
            if (GUILayout.Button("×", _sBtnGhost, GUILayout.Width(26), GUILayout.Height(24)))
                _menuOpen = false;
            GUILayout.EndHorizontal();
            GUILayout.Label("By 123fa98", _sBy);
            GUILayout.Space(6);
            GUILayout.Box(GUIContent.none, _sAccentBar, GUILayout.Height(2), GUILayout.ExpandWidth(true));
            GUILayout.Space(8);

            // ---- status row ----------------------------------------------------
            GUILayout.BeginHorizontal();
            if (listening)
                Tag(Loc.F("● 房主 · {0}/{1} 人在线", 1 + _host.ClientCount, NetHost.MaxClients + 1),
                    _host.ClientCount > 0 ? _sPillOk : _sPillWarn, 26f);
            else if (guestConnected)
                Tag(Loc.F("● 已加入房主 · 我是 #{0}", _guest.ClientId), _sPillOk, 26f);
            else if (guestConnecting)
                Tag(Loc.T("● 正在连接…"), _sPillWarn, 26f);
            else
                Tag(Loc.T("● 未联机"), _sPillDim, 26f);
            GUILayout.FlexibleSpace();
            if (SteamLobby.SteamReady && SteamLobby.OverlayEnabled) Tag(Loc.T("Steam 已就绪"), _sTagOk, 20f);
            else if (SteamLobby.SteamReady) Tag(Loc.T("Steam 覆盖层未启用"), _sTagWarn, 20f);
            else Tag(Loc.T("Steam 未就绪"), _sTagDim, 20f);
            GUILayout.Space(4);
            Tag(scene, _sTag, 20f);
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            Divider();

            if (listening)
            {
                // ---- host: Steam invite + actions ------------------------------
                if (GUILayout.Button(Loc.T("邀请 Steam 好友"), _sBtnPrimary, GUILayout.Height(36), GUILayout.ExpandWidth(true)))
                {
                    if (!SteamLobby.SteamReady)
                        SetStatus(Loc.T("Steam 未就绪：请从 Steam 启动游戏"), 3f);
                    else
                    {
                        SteamLobby.InviteFriends();
                        if (!string.IsNullOrEmpty(SteamLobby.LastError)) SetStatus(SteamLobby.LastError, 3f);
                        else SetStatus(Loc.T("已打开 Steam 邀请窗口：选择好友 → 发送邀请"), 3.5f);
                    }
                }
                GUILayout.Space(6);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(Loc.T("强制同步"), _sBtn, GUILayout.Height(30), GUILayout.ExpandWidth(true)))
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
                            SetStatus(Loc.T("已发送全量同步（机库将重载）"), 2.5f);
                        }
                        else if (!SessionSync.IsInMissionScene())
                        {
                            SessionSync.PublishFromScene();
                            SetStatus(Loc.T("已发送全量同步（会话）"), 2.5f);
                        }
                        else
                        {
                            SetStatus(Loc.T("已发送全量同步"), 2f);
                        }
                    }
                    catch (Exception e) { SetStatus(Loc.F("全量同步失败: {0}", e.Message), 3f); }
                }
                GUILayout.Space(6);
                if (GUILayout.Button(Loc.T("关闭房间"), _sBtnDanger, GUILayout.Height(30), GUILayout.ExpandWidth(true)))
                    StopHost();
                GUILayout.EndHorizontal();

                if (!SteamLobby.SteamReady)
                    GUILayout.Label(Loc.T("Steam 未就绪：从 Steam 启动游戏后即可用 Steam 邀请好友"), _sSmall);
                else if (!SteamLobby.OverlayEnabled)
                    GUILayout.Label(Loc.T("Steam 覆盖层未启用：按 Shift+Tab 启用后，好友邀请窗口才会弹出"), _sSmall);

                GUILayout.Space(12);
                SectionHeader(Loc.T("房间地址"), Loc.F("把下面的 IP 发给对方 · 端口 {0}", _port.Value));
                GUILayout.Space(4);
                var ipList = NetHost.GetLocalIPv4();
                if (ipList.Count == 0)
                {
                    GUILayout.Label(Loc.T("未找到本机 IPv4，检查网络连接"), _sWarn);
                }
                for (int i = 0; i < ipList.Count; i++)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Box(ipList[i], _sAddr, GUILayout.Height(26), GUILayout.ExpandWidth(true));
                    GUILayout.Space(6);
                    if (GUILayout.Button(Loc.T("复制"), _sBtn, GUILayout.Width(52), GUILayout.Height(26)))
                    {
                        try { GUIUtility.systemCopyBuffer = ipList[i]; SetStatus(Loc.F("已复制 {0}", ipList[i]), 2f); }
                        catch { SetStatus(Loc.T("复制失败，请手动记录 IP"), 2f); }
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.Space(12);
                SectionHeader(Loc.T("房间成员"), (1 + _host.ClientCount) + " / " + (NetHost.MaxClients + 1));
                GUILayout.Space(4);
                GUILayout.Box(Loc.T("  #0   房主（我）  ·  localhost"), _sRow, GUILayout.Height(24));
                var members = _host.GetClients();
                for (int i = 0; i < members.Length; i++)
                {
                    bool isSteam = members[i].Id >= SteamHost.IdBase;
                    string idTxt = isSteam
                        ? ("#S" + (members[i].Id - SteamHost.IdBase + 1))
                        : ("#" + members[i].Id);
                    string where = isSteam ? "Steam" : members[i].EndPoint;
                    GUILayout.Box("  " + idTxt + "   " + members[i].Name + "  ·  " + where, _sRow, GUILayout.Height(24));
                }
                if (_host.ClientCount >= NetHost.MaxClients)
                    GUILayout.Label(Loc.T("  房间已满，新连接会被拒绝"), _sWarn);
                if (SteamLobby.HostLobbyId != 0)
                    GUILayout.Label(Loc.F("Steam 房间已创建（好友可见）· 已加入 {0} 人", Mathf.Max(1, SteamLobby.HostLobbyMembers))
                        + (SteamLobby.GameBuildId > 0 ? Loc.F(" · 游戏 build {0}", SteamLobby.GameBuildId) : ""), _sSmall);
            }
            else if (guestConnected || guestConnecting)
            {
                // ---- guest: connected / connecting ------------------------------
                string hostLine;
                if (guestConnected && _guest.IsSteam)
                    hostLine = Loc.T("Steam P2P 直连") + (string.IsNullOrEmpty(_guest.Steam.HostName) ? "" : " · " + _guest.Steam.HostName);
                else
                    hostLine = _guest.HostIp + ":" + _port.Value;
                SectionHeader(Loc.T("已连接的主机"), "");
                GUILayout.Space(4);
                GUILayout.Box("  " + hostLine, _sRow, GUILayout.Height(26));
                if (guestConnected && SteamLobby.JoinedLobbyId != 0)
                    GUILayout.Label(Loc.F("Steam 房间：已加入（成员 {0}）", SteamLobby.JoinedLobbyMembers), _sSmall);
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                if (guestConnecting)
                {
                    if (GUILayout.Button(Loc.T("取消连接"), _sBtn, GUILayout.Height(30), GUILayout.Width(110)))
                        DisconnectGuest();
                }
                if (guestConnected)
                {
                    if (GUILayout.Button(Loc.T("断开连接"), _sBtnDanger, GUILayout.Height(30), GUILayout.Width(110)))
                        DisconnectGuest();
                }
                GUILayout.EndHorizontal();
            }
            else
            {
                // ---- idle: create or join --------------------------------------
                if (GUILayout.Button(Loc.T("创建房间（我当房主）"), _sBtnPrimary, GUILayout.Height(42)))
                    StartHost();

                GUILayout.Space(12);
                SectionHeader(Loc.T("加入别人的房间"), Loc.T("填房主的 IP 地址"));
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                GUILayout.Label("IP", _sSub, GUILayout.Width(20), GUILayout.Height(28));
                GUILayout.Space(4);
                _ipText = GUILayout.TextField(_ipText, 64, _sField, GUILayout.Height(28), GUILayout.ExpandWidth(true));
                GUILayout.Space(6);
                if (GUILayout.Button(Loc.T("连接"), _sBtnPrimary, GUILayout.Width(72), GUILayout.Height(28)))
                    ConnectTo(_ipText);
                GUILayout.EndHorizontal();

                if (!string.IsNullOrEmpty(_lastIp.Value) && _lastIp.Value != _ipText)
                {
                    GUILayout.Space(6);
                    if (GUILayout.Button(Loc.F("上次联机：{0}", _lastIp.Value), _sBtn, GUILayout.Height(26)))
                    {
                        _ipText = _lastIp.Value;
                        ConnectTo(_ipText);
                    }
                }

                GUILayout.Space(8);
                GUILayout.Label(Loc.T(!SteamLobby.SteamReady
                    ? "Steam 未就绪：从 Steam 启动游戏后即可用 Steam 邀请。"
                    : (!SteamLobby.OverlayEnabled
                        ? "Steam 覆盖层未启用：按 Shift+Tab 启用后，才能用邀请窗口邀请好友。"
                        : "Steam 邀请：好友接受邀请后会自动加入；也可以先创建房间，再点「邀请 Steam 好友」。")), _sSmall);
            }

            // ---- diagnostics ---------------------------------------------------
            GUILayout.Space(10);
            Divider();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T(_showDiag ? "▾ 收起详细计数" : "▸ 展开详细计数"), _sBtn, GUILayout.Height(26),
                GUILayout.Width(Loc.IsEn ? 182f : 132f)))
                _showDiag = !_showDiag;
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(Loc.T("导出诊断"), _sBtn, GUILayout.Height(26), GUILayout.Width(Loc.IsEn ? 134f : 84f)))
                ExportDiagnostics();
            GUILayout.EndHorizontal();

            if (_showDiag)
            {
                GUILayout.Space(4);
                if (listening || guestConnected)
                {
                    if (listening)
                    {
                        GUILayout.Label(Loc.F("状态包 发出 {0} · 指令 收到 {1} / 失败 {2}",
                            _host.StatesSent, CommandSync.Applied, CommandSync.Failed), _sDim);
                        GUILayout.Label(Loc.F("操作同步 收到 {0} / 失败 {1} · 点击 发出 {2}",
                            ActionSync.Applied, ActionSync.Failed, CommandSync.Sent), _sDim);
                        GUILayout.Label(Loc.F("乘员交互 发出 {0} · 收到 {1} · 待重试 {2} / 失败 {3}",
                            InteractionSync.Sent, InteractionSync.Applied, InteractionSync.PendingCount, InteractionSync.Failed), _sDim);
                        GUILayout.Label(Loc.F("机库/组员 发出 {0} · 收到 {1} · 待处理 {2} / 失败 {3}",
                            ConfigSync.CrewSent, ConfigSync.CrewApplied, ConfigSync.DeferredCount, ConfigSync.CrewFailed), _sDim);
                        GUILayout.Label(Loc.F("周期对账 发出 {0} · 收到 {1} / 失败 {2}",
                            PeriodicSync.Sent, PeriodicSync.Applied, PeriodicSync.Failures), _sDim);
                        GUILayout.Label(Loc.F("远端弹药 炸弹 标记 {0} · 抑制 {1} · 火箭 抑制 {2} · 待重放 {3}",
                            OrdnanceSync.MarkedBombs, OrdnanceSync.SuppressedBombs, OrdnanceSync.SuppressedRockets, ActionSync.PendingActionCount), _sDim);
                        GUILayout.Label(Loc.F("战斗 伤害 收到 {0} · 结算 应用 {1} · 标记 收到 {2} · 航向 收到 {3}",
                            CombatSync.DmgIn, CombatSync.WorldIn, CombatSync.TagIn, CombatSync.NavIn), _sDim);
                        // v1.3.14: fighter-hit routing (v1.3.10), target list incl. boats (v1.3.11), bomb load (v1.3.12)
                        GUILayout.Label(Loc.F("敌机 命中上报 {0} · 目标 列表 {1} · 弹舱配置 发出 {2}",
                            CombatSync.FighterHitOut, CombatSync.TargetListCount, ConfigSync.BombLoadSent), _sDim);
                        GUILayout.Label(Loc.F("机体 受伤 发出 {0} · 弹仓 收到 {1} · 炮塔 收到 {2}",
                            UnitSync.HullOut, UnitSync.BombIn, UnitSync.GunIn), _sDim);
                        GUILayout.Label(Loc.F("技能 激活 发出 {0} · 收到 {1} · 对账 {2}",
                            AbilitySync.StartsOut, AbilitySync.StartsIn, AbilitySync.StatesIn), _sDim);
                    }
                    else
                    {
                        GUILayout.Label(Loc.F("状态包 收到 {0} / 应用 {1}", _guest.StatesReceived, StateSync.Applied), _sDim);
                        GUILayout.Label(Loc.F("指令 发出 {0} · 操作 发出 {1} / 收到 {2}",
                            CommandSync.Sent, ActionSync.Sent, ActionSync.Applied), _sDim);
                        GUILayout.Label(Loc.F("乘员交互 发出 {0} · 收到 {1} · 待重试 {2} / 失败 {3}",
                            InteractionSync.Sent, InteractionSync.Applied, InteractionSync.PendingCount, InteractionSync.Failed), _sDim);
                        GUILayout.Label(Loc.F("机库/组员 发出 {0} · 收到 {1} · 待处理 {2} / 失败 {3}",
                            ConfigSync.CrewSent, ConfigSync.CrewApplied, ConfigSync.DeferredCount, ConfigSync.CrewFailed), _sDim);
                        GUILayout.Label(Loc.F("周期对账 收到 {0} / 失败 {1}", PeriodicSync.Applied, PeriodicSync.Failures), _sDim);
                        GUILayout.Label(Loc.F("远端弹药 炸弹 标记 {0} · 抑制 {1} · 火箭 抑制 {2} · 待重放 {3}",
                            OrdnanceSync.MarkedBombs, OrdnanceSync.SuppressedBombs, OrdnanceSync.SuppressedRockets, ActionSync.PendingActionCount), _sDim);
                        GUILayout.Label(Loc.F("战斗 伤害 发出 {0} · 血量 应用 {1} · 标记 发出 {2} · 目标 {3}",
                            CombatSync.DmgOut, CombatSync.WorldIn, CombatSync.TagOut, CombatSync.ObjIn), _sDim);
                        // v1.3.14: guest fighter-hit routing + target list + bomb load
                        GUILayout.Label(Loc.F("敌机 本机命中忽略 {0} · 幽灵本地 {1} · 断流放行 {2} · 目标 列表 {3} · 弹舱配置 收到 {4}",
                            CombatSync.FighterHitDropped, CombatSync.FighterHitGhost, CombatSync.FighterHitLocal,
                            CombatSync.TargetListCount, ConfigSync.BombLoadApplied), _sDim);
                        GUILayout.Label(Loc.F("机体 受伤 应用 {0} · 弹仓 应用 {1} · 炮塔 应用 {2}",
                            UnitSync.HullIn, UnitSync.BombIn, UnitSync.GunIn), _sDim);
                        GUILayout.Label(Loc.F("技能 激活 发出 {0} · 收到 {1} · 对账 {2}",
                            AbilitySync.StartsOut, AbilitySync.StartsIn, AbilitySync.StatesIn), _sDim);
                    }
                    // v1.2.8: the current session state at a glance (field debugging)
                    if (listening && _lastSessionPhase != 255)
                        GUILayout.Label(Loc.F("会话 主机 phase={0} mode={1} slot={2} variant={3} ref={4}",
                            _lastSessionPhase, _lastSessionMode, _lastSessionSlot, _lastSessionVariant ?? "", SessionSync.MissionRef ?? ""), _sDim);
                    else if (guestConnected && SessionSync.GuestApplied > 0)
                        GUILayout.Label(Loc.F("会话 已应用 {0}", SessionSync.StateSummary()), _sDim);

                    GUILayout.Label(Loc.F("会话 去重 {0} · 任务跟随跳过 {1} · 暂停守护 {2}",
                        SessionSync.DuplicateIgnored, SessionSync.MissionSkipped, PauseFix.GuardFixes), _sDim);
                    // v1.6.0: enemy aircraft mirror (host roster -> guest puppets)
                    if (!listening)
                        GUILayout.Label(Loc.F("敌机 名单 {0} · 镜像 {1} · 新建 {2} · 移除 {3} · 本地隐藏 {4}",
                            FighterSync.LastRosterCount, FighterSync.PuppetsAlive, FighterSync.PuppetsCreated,
                            FighterSync.PuppetsDestroyed, FighterSync.LocalRetired), _sDim);
                }
                else
                {
                    GUILayout.Label(Loc.T("尚未联机，暂无计数。"), _sDim);
                }
            }

            GUILayout.Space(8);
            GUILayout.Label(Loc.F("最多 {0} 人：1 个房主 + {1} 位加入者，共用同一架飞机。\n"
                + "房主选存档 → 所有人进同一机库 → 只有房主能开始任务。\n"
                + "各自视角/鼠标/选中组员独立；ESC 查看界面不暂停游戏。",
                NetHost.MaxClients + 1, NetHost.MaxClients), _sSmall);

            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 30f));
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
            SetStatus(Loc.F("正在连接 {0} …", ip), 3f);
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
                SetStatus(Loc.T("导出诊断失败：找不到插件目录"), 4f);
                    return;
                }
                string bepDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(pluginDir, ".."));
                string outPath = System.IO.Path.Combine(bepDir, "CoopDiag.txt");
                System.IO.File.WriteAllText(outPath, BuildDiagText(bepDir), new System.Text.UTF8Encoding(false));
                Log.LogInfo("Diagnostics written to " + outPath);
            SetStatus(Loc.F("诊断已写入 {0}", outPath), 5f);
            }
            catch (Exception e)
            {
            SetStatus(Loc.F("导出诊断失败: {0}", e.Message), 5f);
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
            // v1.5.0: Steam lobby/transport state for field debugging (ref. BomberCrewMP diag habits).
            try
            {
                sb.AppendLine("steam     : ready=" + SteamLobby.SteamReady + " user=" + SteamLobby.MyName + " (" + SteamLobby.MySteamId + ")"
                    + " build=" + SteamLobby.GameBuildId + " overlay=" + SteamLobby.OverlayEnabled
                    + " hostLobby=" + SteamLobby.HostLobbyId + " hostLobbyMembers=" + SteamLobby.HostLobbyMembers
                    + " joinedLobby=" + SteamLobby.JoinedLobbyId + " joinedLobbyMembers=" + SteamLobby.JoinedLobbyMembers
                    + " lobbyError=" + SteamLobby.LastError);
            }
            catch { }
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
                + " targetList=" + CombatSync.TargetListCount
                + " | v1.6.0 roster: last=" + FighterSync.LastRosterCount + " puppetsAlive=" + FighterSync.PuppetsAlive
                + " created=" + FighterSync.PuppetsCreated + " removed=" + FighterSync.PuppetsDestroyed
                + " localRetired=" + FighterSync.LocalRetired + " rosterPkts=" + FighterSync.RosterPackets
                + " rosterEntries=" + FighterSync.RosterEntries + " mirrorActive=" + FighterSync.MirrorActive);
            sb.AppendLine("dlc       : installed=" + DlcInstalledList() + " mode=" + CurrentGameModeInfo()
                + " lastDlcCampaignSelected=" + LastDlcSelected());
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
