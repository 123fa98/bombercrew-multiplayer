using System;
using System.Collections.Generic;

namespace Coop
{
    /// <summary>
    /// v1.5.0: UI localisation — 简体中文 (default) / English.
    ///
    /// Every user-visible string in the F8 panel, the toasts and the transport
    /// error messages goes through Loc.T("中文") / Loc.F("中文 {0}", args).
    /// The Chinese text itself is the dictionary key, so:
    ///   - the default language is exactly the text the docs/SMOKE-TEST quote;
    ///   - a missing translation falls back to Chinese instead of a broken key;
    ///   - log lines that the gates look for are untouched.
    ///
    /// Language preference (BepInEx config [UI] Language): "auto" | "zh" | "en".
    /// "auto" follows the Steam language of Bomber Crew when Steam is available
    /// (schinese/tchinese -> zh, anything else -> en) and the Windows UI language
    /// otherwise (zh* -> zh, anything else -> en).
    /// </summary>
    internal static class Loc
    {
        public const string Auto = "auto";
        public const string Zh = "zh";
        public const string En = "en";

        /// <summary>Active UI language: "zh" or "en". Defaults to Chinese.</summary>
        public static string Lang = Zh;

        /// <summary>SteamApps.GetCurrentGameLanguage() once Steam is ready (e.g. "schinese", "english").</summary>
        public static string SteamLanguage = "";

        private static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ---------------- F8 header / status pills / tags ----------------
            { "BOMBER CREW 联机", "BOMBER CREW CO-OP" },
            { "● 房主 · {0}/{1} 人在线", "● Hosting · {0}/{1} online" },
            { "● 已加入房主 · 我是 #{0}", "● Joined host · I am #{0}" },
            { "● 正在连接…", "● Connecting…" },
            { "● 未联机", "● Offline" },
            { "Steam 已就绪", "Steam ready" },
            { "Steam 覆盖层未启用", "Steam overlay off" },
            { "Steam 未就绪", "Steam not ready" },

            // ---------------- host view ----------------
            { "邀请 Steam 好友", "Invite Steam friends" },
            { "强制同步", "Force resync" },
            { "关闭房间", "Close room" },
            { "Steam 未就绪：从 Steam 启动游戏后即可用 Steam 邀请好友", "Steam not ready: launch the game from Steam to invite friends" },
            { "Steam 覆盖层未启用：按 Shift+Tab 启用后，好友邀请窗口才会弹出", "Steam overlay is off: press Shift+Tab to enable it, then the invite dialog can open" },
            { "房间地址", "Room address" },
            { "把下面的 IP 发给对方 · 端口 {0}", "Share this IP with your friends · port {0}" },
            { "未找到本机 IPv4，检查网络连接", "No local IPv4 found — check your network connection" },
            { "复制", "Copy" },
            { "房间成员", "Room members" },
            { "  #0   房主（我）  ·  localhost", "  #0   Host (me)  ·  localhost" },
            { "  房间已满，新连接会被拒绝", "  Room is full — new connections will be rejected" },
            { "Steam 房间已创建（好友可见）· 已加入 {0} 人", "Steam lobby created (friends-only) · {0} in lobby" },
            { " · 游戏 build {0}", " · game build {0}" },

            // ---------------- guest view ----------------
            { "Steam P2P 直连", "Steam P2P direct" },
            { "已连接的主机", "Connected host" },
            { "Steam 房间：已加入（成员 {0}）", "Steam lobby: joined ({0} members)" },
            { "取消连接", "Cancel" },
            { "断开连接", "Disconnect" },

            // ---------------- idle view ----------------
            { "创建房间（我当房主）", "Create room (I'm host)" },
            { "加入别人的房间", "Join someone's room" },
            { "填房主的 IP 地址", "Enter the host's IP address" },
            { "连接", "Join" },
            { "上次联机：{0}", "Last session: {0}" },
            { "Steam 未就绪：从 Steam 启动游戏后即可用 Steam 邀请。", "Steam not ready: launch the game from Steam to use Steam invites." },
            { "Steam 覆盖层未启用：按 Shift+Tab 启用后，才能用邀请窗口邀请好友。", "Steam overlay is off: press Shift+Tab to enable it, then you can invite friends." },
            { "Steam 邀请：好友接受邀请后会自动加入；也可以先创建房间，再点「邀请 Steam 好友」。", "Steam invites: friends join automatically when they accept. Or create a room first, then click “Invite Steam friends”." },

            // ---------------- diagnostics ----------------
            { "▾ 收起详细计数", "▾ Hide detailed counters" },
            { "▸ 展开详细计数", "▸ Show detailed counters" },
            { "导出诊断", "Export diagnostics" },
            { "尚未联机，暂无计数。", "Not connected yet — no counters." },
            // host counters
            { "状态包 发出 {0} · 指令 收到 {1} / 失败 {2}", "State packets out {0} · commands in {1} / failed {2}" },
            { "操作同步 收到 {0} / 失败 {1} · 点击 发出 {2}", "Action sync in {0} / failed {1} · clicks out {2}" },
            { "乘员交互 发出 {0} · 收到 {1} · 待重试 {2} / 失败 {3}", "Crew interactions out {0} · in {1} · retrying {2} / failed {3}" },
            { "机库/组员 发出 {0} · 收到 {1} · 待处理 {2} / 失败 {3}", "Airbase/crew out {0} · in {1} · deferred {2} / failed {3}" },
            { "周期对账 发出 {0} · 收到 {1} / 失败 {2}", "Periodic reconcile out {0} · in {1} / failed {2}" },
            { "远端弹药 炸弹 标记 {0} · 抑制 {1} · 火箭 抑制 {2} · 待重放 {3}", "Remote ordnance bombs marked {0} · suppressed {1} · rockets suppressed {2} · pending replay {3}" },
            { "战斗 伤害 收到 {0} · 结算 应用 {1} · 标记 收到 {2} · 航向 收到 {3}", "Combat damage in {0} · settled {1} · tags in {2} · heading in {3}" },
            { "敌机 命中上报 {0} · 目标 列表 {1} · 弹舱配置 发出 {2}", "Fighter hits reported {0} · target list {1} · bomb load out {2}" },
            { "机体 受伤 发出 {0} · 弹仓 收到 {1} · 炮塔 收到 {2}", "Hull damage out {0} · bomb bay in {1} · turrets in {2}" },
            { "技能 激活 发出 {0} · 收到 {1} · 对账 {2}", "Ability starts out {0} · in {1} · reconciled {2}" },
            // guest counters
            { "状态包 收到 {0} / 应用 {1}", "State packets in {0} / applied {1}" },
            { "指令 发出 {0} · 操作 发出 {1} / 收到 {2}", "Commands out {0} · actions out {1} / in {2}" },
            { "周期对账 收到 {0} / 失败 {1}", "Periodic reconcile in {0} / failed {1}" },
            { "战斗 伤害 发出 {0} · 血量 应用 {1} · 标记 发出 {2} · 目标 {3}", "Combat damage out {0} · health applied {1} · tags out {2} · objectives {3}" },
            { "敌机 本机命中忽略 {0} · 幽灵本地 {1} · 断流放行 {2} · 目标 列表 {3} · 弹舱配置 收到 {4}", "Fighter self-hits ignored {0} · local ghosts {1} · stall passthrough {2} · target list {3} · bomb load in {4}" },
            { "机体 受伤 应用 {0} · 弹仓 应用 {1} · 炮塔 应用 {2}", "Hull damage applied {0} · bomb bay applied {1} · turrets applied {2}" },
            // session lines
            { "敌机 名单 {0} · 镜像 {1} · 新建 {2} · 移除 {3} · 本地隐藏 {4}", "Fighters host roster {0} · mirrored {1} · created {2} · removed {3} · locals hidden {4}" },
            { "会话 主机 phase={0} mode={1} slot={2} variant={3} ref={4}", "Session host phase={0} mode={1} slot={2} variant={3} ref={4}" },
            { "会话 已应用 {0}", "Session applied {0}" },
            { "会话 去重 {0} · 任务跟随跳过 {1} · 暂停守护 {2}", "Session duplicates {0} · mission-follow skipped {1} · pause guard {2}" },

            // ---------------- footer ----------------
            { "最多 {0} 人：1 个房主 + {1} 位加入者，共用同一架飞机。\n房主选存档 → 所有人进同一机库 → 只有房主能开始任务。\n各自视角/鼠标/选中组员独立；ESC 查看界面不暂停游戏。",
              "Up to {0} players: 1 host + {1} guests sharing one bomber.\nHost picks a save → everyone enters the same hangar → only the host can start a mission.\nEach player has their own view / mouse / selected crew; ESC opens the menu without pausing." },

            // ---------------- toasts (SetStatus) ----------------
            { "连接失败: {0}", "Connection failed: {0}" },
            { "房间已创建，最多 {0} 人（房主 + {1} 位加入者）", "Room created — up to {0} players (host + {1} guests)" },
            { "房间已关闭", "Room closed" },
            { "你正在当房主，不能同时接受 Steam 邀请", "You are hosting — you can't accept a Steam invite at the same time" },
            { "已经连上（或正在连接）房主，忽略 Steam 邀请", "Already connected (or connecting) to a host — Steam invite ignored" },
            { "正在接受 Steam 邀请…", "Accepting Steam invite…" },
            { "Steam 房间失效，正在自动重建…", "Steam lobby was lost — re-creating it…" },
            { "房主已关闭 Steam 房间", "The host closed the Steam room" },
            { "Steam 邀请的房主版本是 v{0}，你是 v{1}，请双方用同一版本", "The host's plugin version is v{0}, yours is v{1} — both sides must use the same version" },
            { "房主的游戏版本（build {0}）与你的（build {1}）不同，请双方更新到同一游戏版本", "The host's game build ({0}) differs from yours ({1}) — both sides must run the same game version" },
            { "Steam 邀请信息无效（没有房主 SteamID）", "Invalid Steam invite (no host SteamID)" },
            { "已接受 Steam 邀请，正在通过 Steam 连接房主…", "Steam invite accepted — connecting to the host via Steam…" },
            { "Steam 直连失败，改用局域网/IP 连接 {0} …", "Steam P2P failed — falling back to LAN/IP {0} …" },
            { "Steam 邀请连接失败: {0}", "Steam invite connection failed: {0}" },
            { "Steam 未就绪：请从 Steam 启动游戏", "Steam not ready: please launch the game from Steam" },
            { "已打开 Steam 邀请窗口：选择好友 → 发送邀请", "Steam invite dialog opened: pick a friend → send invite" },
            { "已发送全量同步（机库将重载）", "Full resync sent (hangar will reload)" },
            { "已发送全量同步（会话）", "Full resync sent (session)" },
            { "已发送全量同步", "Full resync sent" },
            { "全量同步失败: {0}", "Full resync failed: {0}" },
            { "已复制 {0}", "Copied {0}" },
            { "复制失败，请手动记录 IP", "Copy failed — please note the IP manually" },
            { "正在连接 {0} …", "Connecting to {0} …" },
            { "导出诊断失败：找不到插件目录", "Diagnostics export failed: plugin directory not found" },
            { "诊断已写入 {0}", "Diagnostics written to {0}" },
            { "导出诊断失败: {0}", "Diagnostics export failed: {0}" },

            // ---------------- Steam lobby errors (SteamLobby.LastError) ----------------
            { "Steam 未就绪（请从 Steam 启动游戏）", "Steam not ready (launch the game from Steam)" },
            { "Steam 覆盖层未启用：请先按 Shift+Tab 启用覆盖层再邀请好友", "Steam overlay is off: press Shift+Tab to enable it, then invite friends" },
            { "Steam 覆盖层未启用（Shift+Tab 开启后再试）", "Steam overlay is off (press Shift+Tab, then try again)" },
            { "创建 Steam 房间超时，请重试", "Creating the Steam lobby timed out — please retry" },
            { "加入 Steam 房间超时（房主可能已取消邀请或房间已关闭）", "Joining the Steam lobby timed out (the invite was cancelled or the lobby closed)" },
            { "创建 Steam 房间失败: {0}", "Failed to create Steam lobby: {0}" },
            { "打开 Steam 邀请窗口失败: {0}", "Failed to open the Steam invite dialog: {0}" },
            { "Steam 房间尚未创建", "Steam lobby has not been created yet" },
            { "加入 Steam 房间失败: {0}", "Failed to join Steam lobby: {0}" },
            { "加入 Steam 房间失败 ({0})", "Failed to join Steam lobby ({0})" },

            // ---------------- transport errors (SteamGuest / NetGuest / hosts) ----------------
            { "Steam 邀请信息无效", "Invalid Steam invite" },
            { "Steam 连接失败: {0}", "Steam connection failed: {0}" },
            { "Steam 连接已断开", "Steam connection closed" },
            { "Steam 连接超时（房主未响应）", "Steam connection timed out (the host did not respond)" },
            { "与房主的 Steam 连接已断开", "Lost the Steam connection to the host" },
            { "协议版本不一致，请双方更新到同一版本", "Protocol version mismatch — both sides must update to the same version" },
            { "主机拒绝了连接", "The host rejected the connection" },
            { "连接超时", "Connection timed out" },
            { "房间已满（最多 {0} 人）", "Room is full (max {0} players)" },
            { "玩家{0}", "Player {0}" },
            { "Steam玩家{0}", "Steam player {0}" },
        };

        public static bool IsEn { get { return Lang == En; } }

        /// <summary>Translate a Chinese UI string (exact match); unknown strings pass through.</summary>
        public static string T(string zh)
        {
            if (zh == null || Lang != En) return zh;
            string en;
            return Map.TryGetValue(zh, out en) ? en : zh;
        }

        /// <summary>Translate a format template and fill in its arguments.</summary>
        public static string F(string zhFormat, params object[] args)
        {
            return string.Format(T(zhFormat), args);
        }

        /// <summary>Normalise a config value to auto / zh / en (anything unknown = auto).</summary>
        public static string Normalize(string value)
        {
            string v = (value ?? "").Trim().ToLowerInvariant();
            if (v == En || v == "english" || v == "en-us" || v == "en-gb") return En;
            if (v == Zh || v == "chinese" || v == "zh-cn" || v == "zh-tw" || v == "zh-hans" || v == "zh-hant") return Zh;
            return Auto;
        }

        /// <summary>
        /// Resolve the configured preference to the language actually used.
        /// auto: Steam game language first (schinese / tchinese -> zh, any other
        /// known Steam language -> en), then the OS UI culture (zh* -> zh, else en).
        /// </summary>
        public static string Resolve(string preference, string steamLanguage, string osCulture)
        {
            string pref = Normalize(preference);
            if (pref == Zh || pref == En) return pref;
            string s = (steamLanguage ?? "").Trim().ToLowerInvariant();
            if (s.Length > 0)
            {
                if (s == "schinese" || s == "tchinese" || s == "chinese" || s.StartsWith("zh")) return Zh;
                if (s == "english" || s == "en" || s.StartsWith("en-")) return En;
                return En;      // a Steam language we do not ship -> English
            }
            string o = (osCulture ?? "").Trim().ToLowerInvariant();
            if (o.StartsWith("zh")) return Zh;
            if (o.Length > 0) return En;
            return Zh;
        }
    }
}
