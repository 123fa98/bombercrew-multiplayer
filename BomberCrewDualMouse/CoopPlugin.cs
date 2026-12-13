using System;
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
        public const string PluginVersion = "1.0.2";

        internal static ManualLogSource Log;
        public static CoopPlugin Local;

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
        private float _sessionPollTimer;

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
                if (Input.GetKeyDown(KeyCode.F8)) _menuOpen = !_menuOpen;

                // Replay any queued actions once the bomber exists (both sides).
                ActionSync.ReplayPending();

                // Guest: ease the aircraft onto the host pose every frame (smooth,
                // instead of one jump per 10 Hz packet).
                StateSync.Tick(Time.deltaTime);

                // Both sides: flush batched damage; host publishes authoritative
                // target health / tags and the objective checklist.
                CombatSync.Tick(Time.deltaTime);

                // Both sides: aircraft integrity, bomb racks, turret stations.
                UnitSync.Tick(Time.deltaTime);

                // Both sides: support ability timers (cooldown / active buff).
                AbilitySync.Tick(Time.deltaTime);

                // ESC repair is driven by PauseFix from MainActionButtonMonitor.Update,
                // so it keeps working even if another sync tick throws here.

                // Host: replay guest commands, relay them to the other guests,
                // publish world state.
                if (_host != null && _host.Listening)
                {
                    NetHost.InMsg msg;
                    while (_host.TryDequeueInbox(out msg))
                    {
                        if (msg.Type != NetIo.MSG_CMD) continue;
                        try { CommandSync.Apply(msg.Payload); }
                        catch (Exception e) { Log.LogWarning("Host replay failed: " + e.Message); }
                        // The host already executed it locally; the originator
                        // executed it on its own machine. Relay to the rest only.
                        _host.RelayCommand(msg.Payload, msg.SenderId);
                    }

                    // Late joiners get a session snapshot addressed ONLY to them.
                    // A broadcast here would replay LoadGame on guests already in
                    // flight and drag everyone back to the airbase.
                    int joinedId;
                    while (_host.TryTakeJoin(out joinedId))
                    {
                        byte[] snapshot = SessionSync.BuildFromScene();
                        if (snapshot != null)
                        {
                            _host.SendSessionTo(joinedId, snapshot);
                            Log.LogInfo("Sent session snapshot to new guest #" + joinedId);
                        }
                    }

                    if (_host.Connected)
                    {
                        _stateTimer += Time.unscaledDeltaTime;
                        float interval = 1f / Mathf.Clamp(_syncHz.Value, 1, 30);
                        if (_stateTimer >= interval)
                        {
                            _stateTimer = 0f;
                            _host.SendState(StateSync.Build());
                        }

                        // Host: poll session state and broadcast on change (reliable
                        // regardless of which flow path the game took).
                        _sessionPollTimer += Time.unscaledDeltaTime;
                        if (_sessionPollTimer >= 0.5f)
                        {
                            _sessionPollTimer = 0f;
                            PollAndPublishSession();
                            CombatSync.SendObjectives();
                        }
                    }
                }

                // Guest: replay host commands, ease onto host state.
                if (_guest != null && _guest.Connected)
                {
                    NetGuest.InMsg msg;
                    while (_guest.TryDequeueInbox(out msg))
                    {
                        if (msg.Type == NetIo.MSG_CMD) CommandSync.Apply(msg.Payload);
                    }

                    byte[] session = _guest.TakeLatestSession();
                    if (session != null) SessionSync.Apply(session);

                    byte[] state = _guest.TakeLatestState();
                    if (state != null)
                    {
                        StateSync.Apply(state);
                        // Guest only trusts the host's aircraft while packets flow.
                        UnitSync.NoteHostPacket();
                    }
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
                        + " actApplied=" + ActionSync.Applied);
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
            _host.Start(_port.Value);
            SetStatus("房间已创建，最多 " + (NetHost.MaxClients + 1) + " 人（房主 + "
                + NetHost.MaxClients + " 位加入者）", 4f);
        }

        private void StopHost()
        {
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
                _windowRect = GUI.Window(0xBC0F, _windowRect, DrawWindow, "Bomber Crew 联机 v" + PluginVersion);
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
                    _guest.Disconnect();
                if (guestConnected && GUILayout.Button("断开连接", _button, GUILayout.Height(24)))
                    _guest.Disconnect();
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
                    GUILayout.Label("战斗 伤害 收到 " + CombatSync.DmgIn + " · 结算 应用 " + CombatSync.WorldIn
                        + " · 标记 收到 " + CombatSync.TagIn + " · 航向 收到 " + CombatSync.NavIn, _dim);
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
                    GUILayout.Label("战斗 伤害 发出 " + CombatSync.DmgOut + " · 血量 应用 " + CombatSync.WorldIn
                        + " · 标记 发出 " + CombatSync.TagOut + " · 目标 " + CombatSync.ObjIn, _dim);
                    GUILayout.Label("机体 受伤 应用 " + UnitSync.HullIn + " · 弹仓 应用 " + UnitSync.BombIn
                        + " · 炮塔 应用 " + UnitSync.GunIn, _dim);
                    GUILayout.Label("技能 激活 发出 " + AbilitySync.StartsOut + " · 收到 " + AbilitySync.StartsIn
                        + " · 对账 " + AbilitySync.StatesIn, _dim);
                }
                GUILayout.Label("会话 去重 " + SessionSync.DuplicateIgnored
                    + " · 任务跟随跳过 " + SessionSync.MissionSkipped
                    + " · 暂停守护 " + PauseFix.GuardFixes, _dim);
            }

            GUILayout.FlexibleSpace();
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

                bool changed = scene != _lastSessionScene
                    || phase != _lastSessionPhase
                    || mode != _lastSessionMode
                    || slot != _lastSessionSlot;

                if (changed)
                {
                    _lastSessionScene = scene;
                    _lastSessionPhase = phase;
                    _lastSessionMode = mode;
                    _lastSessionSlot = slot;
                    SessionSync.PublishFromScene();
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("PollAndPublishSession failed: " + e.Message);
            }
        }

        private void OnLevelWasLoaded(int level)
        {
            StateSync.LastSceneWarning = "";
            // New scene: every object binding cached for the old mission is gone.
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
