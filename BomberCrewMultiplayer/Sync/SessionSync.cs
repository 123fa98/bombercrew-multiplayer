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
    /// Full-session lobby sync (v0.5).
    ///
    /// The host is the authority for the whole game flow, not just the mission.
    /// The host broadcasts its current *scene state* (menu / airbase / mission),
    /// plus the save slot + save JSON, and the guest follows.
    ///
    /// Protocol v2 (MSG_SESSION):
    ///   [byte version=2][byte phase][byte mode][byte slot]
    ///   [str savePrefix][str saveJson][str missionRef]
    ///   [byte reloadAirbase] (v1.1.3, optional for older senders)
    ///   [str endlessVariant] (v1.2.2, optional; asset name of the host's
    ///        EndlessModeVariant so the guest plays the same endless pack)
    ///
    ///   phase: 0=menu, 1=airbase, 2=mission
    ///   mode:  0=standard campaign, 1=endless mode
    /// </summary>
    internal static class SessionSync
    {
        public const byte VERSION = 2;
        public const byte PHASE_MENU = 0;
        public const byte PHASE_AIRBASE = 1;
        public const byte PHASE_MISSION = 2;

        public const byte MODE_STANDARD = 0;
        public const byte MODE_ENDLESS = 1;

        public static int HostSent;
        public static int GuestApplied;

        public static byte Phase;
        public static byte Mode;
        public static int Slot = -1;
        public static string MissionRef = "";

        // v1.0.1: a snapshot used to be re-applied on EVERY delivery (new join,
        // OnLevelWasLoaded, 0.5 s poll). PHASE_MISSION then ran LoadGame +
        // GoToMission back-to-back, dragging the guest out of a running mission
        // into a full reload loop. Remember the last applied state and ignore
        // byte-identical snapshots. Note: scene name is deliberately NOT part of
        // the key - only the semantic session state matters.
        private static bool _hasApplied;
        private static byte _lastPhase = 255;
        private static byte _lastMode = 255;
        private static int _lastSlot = -999;
        private static string _lastMissionRef = "\x00init\x00";
        private static string _lastVariant = "\x00init\x00";   // v1.2.2 endless variant in the dedup key
        public static int DuplicateIgnored;
        public static int MissionSkipped;

        // v1.0.8: staged mission follow. Calling GameFlow.GoToMission directly from
        // inside the network-packet apply (CoopPlugin.Update) made the guest freeze
        // right after GoToMission's save block: the host's save files were written,
        // then no further plugin log line appeared for 18 s (main thread blocked
        // inside the mission-load start) — while the host kept running.
        // The follow-up is now queued and driven by TickMissionFollow() on LATER
        // frames, with step logging. The airbase load and the mission load are
        // strictly separate (never two load calls in one frame), and every step is
        // visible in LogOutput.log so a stall localises itself.
        private static bool _followActive;
        private static byte _followMode;
        private static int _followSlot;
        private static string _followMissionRef = "";
        private static string _followVariant = "";   // v1.2.2
        private static string _followPrefix = "";
        private static string _followSaveJson = "";
        private static byte[] _followPayload;
        private static int _followDelayFrames;
        private static int _followAttempts;
        private static float _followWaitUntil;
        private static bool _followLoggedLoading;
        private static bool _followLoggedAirbase;
        private const int FollowMaxAttempts = 3;
        private const float FollowTimeoutSeconds = 30f;

        // ------------------------------------------------------------------
        // host: publish current scene state
        // ------------------------------------------------------------------

        public static void PublishFromScene()
        {
            PublishFromScene(false);
        }

        /// <summary>
        /// v1.1.3: publish the session state. <paramref name="reloadAirbase"/> asks
        /// guests that are already in the airbase to reload it from the host's save
        /// JSON anyway (used after the host's debrief settlement writes the save, so
        /// the guest's airbase converges to the host's post-debrief state).
        /// </summary>
        public static void PublishFromScene(bool reloadAirbase)
        {
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsHost) return;

            byte[] payload = BuildFromScene(reloadAirbase);
            if (payload == null) return;
            plugin.SendSession(payload);       // broadcast: everyone follows a scene change
            HostSent++;
            CoopPlugin.Log.LogInfo("Session published: scene=" + SceneNameForLog()
                + (reloadAirbase ? " (reload airbase requested)" : ""));
        }

        /// <summary>v1.1.3: host finished the debrief settlement (save written) —
        /// push the post-debrief save to all guests and make them reload the airbase.</summary>
        public static void PublishAfterDebrief()
        {
            try
            {
                CoopPlugin plugin = CoopPlugin.Local;
                if (plugin == null || !plugin.IsHost) return;
                if (!IsInAirbaseScene()) return;
                PublishFromScene(true);
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("PublishAfterDebrief failed: " + e.Message);
            }
        }

        /// <summary>
        /// Build the current session snapshot WITHOUT sending it. Used for a late
        /// joiner: only that one guest may receive it, because replaying a session
        /// on guests already in flight would run LoadGame and pull them back to the
        /// airbase. Returns null for transient/loading scenes.
        /// </summary>
        public static byte[] BuildFromScene()
        {
            return BuildFromScene(false);
        }

        public static byte[] BuildFromScene(bool reloadAirbase)
        {
            try
            {
                string scene = "";
                try { scene = SceneManager.GetActiveScene().name; } catch { }

                // Transient scenes (RepoolingScene, AsyncLoadGameConstants, loading
                // shims) must never be broadcast: they appear mid-transition and would
                // otherwise be classified as "menu", yanking the guest back.
                if (IsTransientScene(scene))
                    return null;

                byte phase = PHASE_MENU;
                if (scene.Contains("Mission"))
                    phase = PHASE_MISSION;
                else if (scene.Contains("Airbase") || scene.Contains("Hangar"))
                    phase = PHASE_AIRBASE;

                byte mode = MODE_STANDARD;
                try
                {
                    if (Singleton<GameFlow>.Instance.GetGameMode().UseEndlessDifficulty())
                        mode = MODE_ENDLESS;
                }
                catch { }

                int slot = -1;
                try { slot = Singleton<SaveDataContainer>.Instance.GetCurrentSlot(); } catch { }

                string prefix = "BC_SaveSlotV2_";
                try { prefix = Singleton<GameFlow>.Instance.GetGameMode().GetSaveDataPrefix(); } catch { }

                string saveJson = "";
                if (slot >= 0)
                {
                    try { saveJson = FileSystem.ReadAllText(prefix + slot + ".dat"); }
                    catch { }
                }

                var w = new PayloadWriter();
                w.Byte(VERSION);
                w.Byte(phase);
                w.Byte(mode);
                w.Byte((byte)(slot < 0 ? 255 : Mathf.Clamp(slot, 0, 15)));
                w.Str(prefix);
                w.Str(saveJson ?? "");
                w.Str(MissionRef ?? "");
                // v1.1.3: additive trailing byte (older readers ignore it).
                w.Byte(reloadAirbase ? (byte)1 : (byte)0);
                // v1.2.2: additive trailing string — the host's endless variant asset
                // name ("" in standard campaign). Older readers stop after reload.
                w.Str(EndlessVariantName());

                return w.ToArray();
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("BuildFromScene failed: " + e.Message);
                return null;
            }
        }

        private static string SceneNameForLog()
        {
            try { return SceneManager.GetActiveScene().name; } catch { return "?"; }
        }

        // ------------------------------------------------------------------
        // v1.2.2: endless-mode variant (pack) sync
        // ------------------------------------------------------------------

        /// <summary>v1.2.8: one-line summary of the guest's LAST APPLIED session state
        /// for the F8 panel (phase / mode / slot / mission ref / endless variant).</summary>
        public static string StateSummary()
        {
            try
            {
                return "phase=" + Phase + " mode=" + Mode + " slot=" + Slot
                    + " ref=" + (MissionRef ?? "")
                    + (Mode == MODE_ENDLESS ? " variant=" + (_lastVariant ?? "") : "");
            }
            catch { return "?"; }
        }

        /// <summary>Host: the endless variant currently selected ("" when not in
        /// endless mode). The Unity asset name is the game's own key
        /// (LastSeenEndlessLoadout(variant.name), SetLoadout presets).</summary>
        public static string EndlessVariantName()
        {
            try
            {
                if (!Singleton<GameFlow>.Instance.GetGameMode().UseEndlessDifficulty()) return "";
                return CurrentEndlessVariantName();
            }
            catch { return ""; }
        }

        private static string CurrentEndlessVariantName()
        {
            try
            {
                var emf = Singleton<EndlessModeGameFlow>.Instance;
                if (emf == null) return "";
                var v = emf.GetCurrentEndlessMode();
                return v != null ? (v.name ?? "") : "";
            }
            catch { return ""; }
        }

        // ------------------------------------------------------------------
        // v1.2.3: GameMode (campaign / DLC pack / endless mode) sync
        // ------------------------------------------------------------------

        private static readonly Dictionary<string, GameMode> _modeByPrefix = new Dictionary<string, GameMode>();

        /// <summary>v1.2.3: make the guest's GameMode match the host's save prefix.
        /// DLC campaigns and DLC endless packs use their own GameMode asset (own
        /// m_saveGamePrefix / airbase scene / mission scene / crew size); before
        /// this the guest always loaded with whatever mode it had (default standard
        /// or default endless), i.e. the WRONG save file and possibly the wrong scene
        /// for a DLC campaign.</summary>
        private static void ApplyGameModeForPrefix(string prefix)
        {
            try
            {
                if (string.IsNullOrEmpty(prefix)) return;
                var gf = Singleton<GameFlow>.Instance;
                if (gf == null) return;
                GameMode cur = gf.GetGameMode();
                if (cur != null && cur.GetSaveDataPrefix() == prefix) return;   // already right

                GameMode gm = FindGameModeByPrefix(prefix);
                if (gm != null)
                {
                    gf.SetGameMode(gm);
                    CoopPlugin.Log.LogInfo("GameMode synced: prefix=" + prefix + " (" + gm.name + ")");
                }
                else
                {
                    CoopPlugin.Log.LogWarning("GameMode for save prefix '" + prefix
                        + "' not found on guest (kept current: "
                        + (cur != null ? cur.GetSaveDataPrefix() : "null") + ").");
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("GameMode sync failed: " + e.Message); }
        }

        private static GameMode FindGameModeByPrefix(string prefix)
        {
            try
            {
                GameMode cached;
                if (_modeByPrefix.TryGetValue(prefix, out cached) && cached != null) return cached;
            }
            catch { }

            var list = new List<GameMode>();
            // default standard mode (GameFlow.m_defaultGameMode)
            try
            {
                var f = AccessTools.Field(typeof(GameFlow), "m_defaultGameMode");
                var gm = f != null ? f.GetValue(Singleton<GameFlow>.Instance) as GameMode : null;
                if (gm != null) list.Add(gm);
            }
            catch { }
            // StartScreen: standard + default endless game modes
            try
            {
                var ss = UnityEngine.Object.FindObjectOfType<StartScreen>();
                if (ss != null)
                {
                    string[] names = { "m_gameModeStandard", "m_gameModeEndless" };
                    for (int i = 0; i < names.Length; i++)
                    {
                        var f = AccessTools.Field(typeof(StartScreen), names[i]);
                        var gm = f != null ? f.GetValue(ss) as GameMode : null;
                        if (gm != null) list.Add(gm);
                    }
                }
            }
            catch { }
            // DLC pack selection popups (prefabs referenced by StartScreen, may be inactive)
            try
            {
                var packs = UnityEngine.Resources.FindObjectsOfTypeAll<EndlessModePackSelect>();
                if (packs != null)
                    for (int i = 0; i < packs.Length; i++)
                    {
                        var p = packs[i];
                        if (p == null) continue;
                        var f = AccessTools.Field(typeof(EndlessModePackSelect), "m_defaultGameMode");
                        var gm = f != null ? f.GetValue(p) as GameMode : null;
                        if (gm != null) list.Add(gm);
                        AddDlcModes(list, AccessTools.Field(typeof(EndlessModePackSelect), "m_dlcToLookFor"), p);
                        AddDlcModes(list, AccessTools.Field(typeof(EndlessModePackSelect), "m_dlcToLookFor2"), p);
                    }
            }
            catch { }
            try
            {
                var packs2 = UnityEngine.Resources.FindObjectsOfTypeAll<CampaignModePackSelect>();
                if (packs2 != null)
                    for (int i = 0; i < packs2.Length; i++)
                    {
                        var p = packs2[i];
                        if (p == null) continue;
                        var f = AccessTools.Field(typeof(CampaignModePackSelect), "m_defaultGameMode");
                        var gm = f != null ? f.GetValue(p) as GameMode : null;
                        if (gm != null) list.Add(gm);
                        AddDlcModes(list, AccessTools.Field(typeof(CampaignModePackSelect), "m_dlcToLookFor"), p);
                    }
            }
            catch { }
            // any loaded GameMode asset (last resort)
            try
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<GameMode>();
                if (all != null)
                    for (int i = 0; i < all.Length; i++)
                        if (all[i] != null) list.Add(all[i]);
            }
            catch { }

            for (int i = 0; i < list.Count; i++)
            {
                try
                {
                    if (list[i] != null && list[i].GetSaveDataPrefix() == prefix)
                    {
                        _modeByPrefix[prefix] = list[i];
                        return list[i];
                    }
                }
                catch { }
            }
            return null;
        }

        private static void AddDlcModes(List<GameMode> list, FieldInfo dlcNameField, object holder)
        {
            try
            {
                if (dlcNameField == null || holder == null) return;
                string name = dlcNameField.GetValue(holder) as string;
                if (string.IsNullOrEmpty(name)) return;
                var ex = Singleton<DLCManager>.Instance.LoadAssetFromBundle<DLCExpansionCampaign>(name, "CAMPAIGN_" + name);
                if (ex == null) return;
                var g1 = ex.GetGameMode();
                if (g1 != null) list.Add(g1);
                var g2 = ex.GetEndlessGameMode();
                if (g2 != null) list.Add(g2);
            }
            catch { }
        }

        /// <summary>Guest: select the host's endless variant by asset name (all
        /// variants are serialized on EndlessModeGameFlow.m_allVariants).</summary>
        private static void ApplyEndlessVariant(string variantName)
        {
            try
            {
                if (string.IsNullOrEmpty(variantName)) return;
                var emf = Singleton<EndlessModeGameFlow>.Instance;
                if (emf == null) return;
                var cur = emf.GetCurrentEndlessMode();
                if (cur != null && cur.name == variantName) return;

                EndlessModeVariant pick = null;
                try
                {
                    var f = AccessTools.Field(typeof(EndlessModeGameFlow), "m_allVariants");
                    var arr = f != null ? f.GetValue(emf) as EndlessModeVariant[] : null;
                    if (arr != null)
                        for (int i = 0; i < arr.Length; i++)
                            if (arr[i] != null && arr[i].name == variantName) { pick = arr[i]; break; }
                }
                catch { }
                if (pick == null)
                {
                    try
                    {
                        var f2 = AccessTools.Field(typeof(EndlessModeGameFlow), "m_defaultVariant");
                        pick = f2 != null ? f2.GetValue(emf) as EndlessModeVariant : null;
                    }
                    catch { }
                }
                if (pick == null)
                {
                    CoopPlugin.Log.LogWarning("Endless variant '" + variantName + "' not found on guest (kept current).");
                    return;
                }
                emf.SetEndlessModeVariant(pick);
                CoopPlugin.Log.LogInfo("Endless variant synced: " + variantName);
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("Endless variant sync failed: " + e.Message); }
        }

        /// <summary>
        /// v1.1.4: forget what we had already applied. Called when the guest
        /// connection drops so that a reconnect always re-evaluates the host's
        /// current snapshot (otherwise the same (phase,mode,slot,missionRef) would
        /// be ignored as a "duplicate" even though the local state may have changed
        /// while disconnected).
        /// </summary>
        public static void ResetApplied()
        {
            try
            {
                _hasApplied = false;
                _lastPhase = 255;
                _lastMode = 255;
                _lastSlot = -999;
                _lastMissionRef = "\x00init\x00";
                _lastVariant = "\x00init\x00";
                FinishMissionFollow();
                CoopPlugin.Log.LogInfo("Session tracking reset (disconnected) — next snapshot will be re-evaluated.");
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // guest: apply a session snapshot
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
            CoopPlugin.MarkStep("sessionApply:enter len=" + payload.Length + " phase=" + payload[1]);
            try
            {
                PayloadReader r = new PayloadReader(payload);
                byte version = r.Byte();
                byte phase = r.Byte();
                byte mode = r.Byte();
                int slot = r.Byte();
                if (slot == 255) slot = -1;
                string prefix = r.Str();
                string saveJson = r.Str();
                string missionRef = r.Str();
                // v1.1.3: optional trailing "reload the airbase from this save" flag.
                bool reloadAirbase = false;
                try { if (r.HasMore) reloadAirbase = r.Byte() != 0; } catch { }
                // v1.2.2: optional trailing endless variant name (older hosts send none).
                string endlessVariant = "";
                try { if (r.HasMore) endlessVariant = r.Str() ?? ""; } catch { }

                Phase = phase;
                Mode = mode;
                Slot = slot;
                MissionRef = missionRef;

                // v1.0.8: a follow-up for the same semantic state is already being
                // staged — ignore the redundant snapshot (and do not reset it).
                // v1.3.15: variant / prefix are part of the key too — a host that
                // switches endless pack (or GameMode prefix) while the follow is
                // still pending must not have its new snapshot swallowed.
                if (_followActive && phase == PHASE_MISSION
                    && _followMode == mode && _followSlot == slot
                    && _followMissionRef == (missionRef ?? "")
                    && _followVariant == (endlessVariant ?? "")
                    && _followPrefix == (prefix ?? ""))
                {
                    DuplicateIgnored++;
                    if (DuplicateIgnored <= 3)
                        CoopPlugin.Log.LogInfo("Session ignored (phase=2 follow already pending)");
                    return;
                }

                // The host moved on (menu / airbase): cancel a queued mission follow.
                if (_followActive && phase != PHASE_MISSION)
                {
                    CoopPlugin.Log.LogInfo("MissionFollow: cancelled (host is now phase=" + phase + ")");
                    FinishMissionFollow();
                }

                // v1.0.1: this guard used to be a comment only. Without it every
                // redundant phase=2 snapshot restarted a full level load.
                // v1.0.3: the "applied" state is only committed once the follow-up
                // actually takes effect. If we record it up front and then skip the
                // mission (level still loading), the real snapshot becomes a
                // "duplicate" and the guest is stranded in the airbase.
                if (!reloadAirbase && _hasApplied
                    && _lastPhase == phase && _lastMode == mode
                    && _lastSlot == slot && _lastMissionRef == (missionRef ?? "")
                    && _lastVariant == (endlessVariant ?? ""))
                {
                    DuplicateIgnored++;
                    if (DuplicateIgnored <= 3)
                        CoopPlugin.Log.LogInfo("Session ignored (duplicate phase=" + phase
                            + " slot=" + slot + " missionRef=" + (missionRef ?? "")
                            + " variant=" + (endlessVariant ?? "") + ")");
                    return;
                }

                CoopPlugin.Log.LogInfo("Session received: phase=" + phase + " mode=" + mode + " slot=" + slot
                    + (mode == MODE_ENDLESS ? " variant=" + endlessVariant : ""));

                CoopPlugin.MarkStep("sessionApply:dispatch phase=" + phase);
                SessionFollow.Run(() =>
                {
                    switch (phase)
                    {
                        case PHASE_MENU:
                            ApplyMenu();
                            CommitApplied(phase, mode, slot, missionRef, endlessVariant);
                            break;
                        case PHASE_AIRBASE:
                            ApplyAirbase(mode, slot, prefix, saveJson, reloadAirbase, endlessVariant);
                            CommitApplied(phase, mode, slot, missionRef, endlessVariant);
                            break;
                        case PHASE_MISSION:
                            // v1.0.1: NEVER pull a guest that is already in the
                            // mission back through the airbase. LoadGame +
                            // GoToMission used to start two LoadLevel coroutines
                            // in one frame; GameFlow serialises them with
                            // m_isLoadingLevel, and each one ends with
                            // SetPaused(false) - which also broke ESC pause.
                            if (IsInMissionScene())
                            {
                                MissionSkipped++;
                                if (MissionSkipped <= 3)
                                    CoopPlugin.Log.LogInfo("Session phase=2 skipped (guest already in mission).");
                                CommitApplied(phase, mode, slot, missionRef, endlessVariant);
                                break;
                            }
                            // v1.0.8: do NOT call GoToMission (or LoadGame) from inside
                            // this network-apply call stack. Queue a staged follow that
                            // TickMissionFollow() runs on later frames, once the scene
                            // has settled: logged, split into "ensure airbase" and
                            // "enter mission" steps, so the airbase load and the
                            // mission load can never be started in the same frame.
                            QueueMissionFollow(mode, slot, missionRef, prefix, saveJson, payload, endlessVariant);
                            break;
                    }
                });

                GuestApplied++;
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("Session apply failed: " + e.Message);
            }
        }

        // ------------------------------------------------------------------
        // guest application helpers
        // ------------------------------------------------------------------

        /// <summary>Commit the dedup key only once a snapshot really took effect.</summary>
        private static void CommitApplied(byte phase, byte mode, int slot, string missionRef,
            string endlessVariant = "")
        {
            _hasApplied = true;
            _lastPhase = phase;
            _lastMode = mode;
            _lastSlot = slot;
            _lastMissionRef = missionRef ?? "";
            _lastVariant = endlessVariant ?? "";
        }

        // ------------------------------------------------------------------
        // v1.0.8: staged mission follow (guest side)
        // ------------------------------------------------------------------

        private static void QueueMissionFollow(byte mode, int slot, string missionRef,
            string prefix, string saveJson, byte[] payload, string endlessVariant = "")
        {
            _followActive = true;
            _followMode = mode;
            _followSlot = slot;
            _followMissionRef = missionRef ?? "";
            _followVariant = endlessVariant ?? "";
            _followPrefix = prefix ?? "";
            _followSaveJson = saveJson ?? "";
            _followPayload = payload;
            _followDelayFrames = 2;                 // let the current frame finish
            _followAttempts = 0;
            _followWaitUntil = Time.unscaledTime + FollowTimeoutSeconds;
            _followLoggedLoading = false;
            _followLoggedAirbase = false;
            CoopPlugin.MarkStep("missionFollow:queued ref=" + _followMissionRef);

            CoopPlugin.Log.LogInfo("MissionFollow: queued (ref=" + _followMissionRef
                + " scene=" + SceneNameForLog() + " loading=" + IsLoading() + ")");
        }

        private static void FinishMissionFollow()
        {
            _followActive = false;
            _followPayload = null;
            _followMissionRef = "";
            _followVariant = "";
            _followPrefix = "";
            _followSaveJson = "";
            _followDelayFrames = 0;
            _followAttempts = 0;
            _followLoggedLoading = false;
            _followLoggedAirbase = false;
        }

        /// <summary>
        /// Drives a queued phase=2 follow from CoopPlugin.Update (guest, every frame).
        /// Steps, each on its own frame and each logged:
        ///   1. already in mission          -> commit + done
        ///   2. level load still running    -> wait
        ///   3. not in airbase yet          -> start the airbase load (LoadGame) once
        ///   4. airbase settled             -> call GoToMission (the game's own entry)
        ///   5. GoToMission returned        -> commit + done (mission load in progress)
        /// If GoToMission does not take (returns false / load never starts), retry a
        /// bounded number of times and log a warning instead of hanging silently.
        /// </summary>
        public static void TickMissionFollow()
        {
            if (!_followActive) return;

            try
            {
                CoopPlugin.MarkStep("tickFollow:scene=" + SceneNameForLog() + " loading=" + IsLoading());
                if (_followDelayFrames > 0)
                {
                    _followDelayFrames--;
                    return;
                }

                if (IsInMissionScene())
                {
                    CoopPlugin.Log.LogInfo("MissionFollow: guest is in mission (scene=" + SceneNameForLog() + ")");
                    CommitApplied(PHASE_MISSION, _followMode, _followSlot, _followMissionRef, _followVariant);
                    FinishMissionFollow();
                    return;
                }

                if (IsLoading())
                {
                    if (!_followLoggedLoading)
                    {
                        _followLoggedLoading = true;
                        CoopPlugin.Log.LogInfo("MissionFollow: waiting for level load (scene="
                            + SceneNameForLog() + ")");
                    }
                    return;
                }
                _followLoggedLoading = false;

                if (Time.unscaledTime > _followWaitUntil)
                {
                    CoopPlugin.Log.LogWarning("MissionFollow: timed out (scene=" + SceneNameForLog()
                        + " loading=" + IsLoading() + " attempts=" + _followAttempts
                        + " ref=" + _followMissionRef + ")");
                    FinishMissionFollow();
                    return;
                }

                if (!IsInAirbaseScene())
                {
                    // Not in the airbase (e.g. joined straight into a mission):
                    // first bring the guest to the airbase with ONE load, then on a
                    // later frame follow into the mission. Never both in one frame.
                    if (!_followLoggedAirbase)
                    {
                        _followLoggedAirbase = true;
                        CoopPlugin.Log.LogInfo("MissionFollow: not in airbase (scene=" + SceneNameForLog()
                            + "), loading the airbase first.");
                    }
                    ApplyAirbase(_followMode, _followSlot, _followPrefix, _followSaveJson, false, _followVariant);
                    _followDelayFrames = 2;
                    return;
                }

                // In the airbase and no load running: call the game's own mission entry.
                _followAttempts++;
                CoopPlugin.Log.LogInfo("MissionFollow: calling GoToMission (attempt=" + _followAttempts
                    + " ref=" + _followMissionRef + " scene=" + SceneNameForLog()
                    + " loading=" + IsLoading() + ")");
                bool ok = ApplyMission(_followMode, _followMissionRef);
                CoopPlugin.Log.LogInfo("MissionFollow: GoToMission returned ok=" + ok
                    + " loading=" + IsLoading() + " scene=" + SceneNameForLog());

                if (ok)
                {
                    CommitApplied(PHASE_MISSION, _followMode, _followSlot, _followMissionRef, _followVariant);
                    FinishMissionFollow();
                    return;
                }

                if (_followAttempts >= FollowMaxAttempts)
                {
                    CoopPlugin.Log.LogWarning("MissionFollow: GoToMission did not take (attempts="
                        + _followAttempts + " ref=" + _followMissionRef + " scene=" + SceneNameForLog() + ")");
                    FinishMissionFollow();
                }
                else
                {
                    _followDelayFrames = 30;       // retry about half a second later
                }
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("MissionFollow failed: " + e.Message);
                FinishMissionFollow();
            }
        }

        private static void ApplyMenu()
        {
            try
            {
                if (IsInMissionOrAirbase())
                    SessionFollow.Run(() => Singleton<GameFlow>.Instance.ReturnToMainMenu());
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("ApplyMenu failed: " + e.Message); }
        }

        private static void ApplyAirbase(byte mode, int slot, string prefix, string saveJson,
            bool forceReload = false, string endlessVariant = "")
        {
            if (slot < 0) return;
            CoopPlugin.MarkStep("applyAirbase slot=" + slot + " mode=" + mode + " force=" + forceReload);
            try
            {
                // Already in the correct airbase for this slot & mode? no-op.
                // v1.1.3: the slot must match too (the host may load another slot
                // while the guest is already in the airbase), and a host-requested
                // reload (after the debrief settlement) always reloads.
                // v1.2.2: in endless mode the variant (pack) must match too — the host
                // switching packs mid-airbase has to reload the guest into the same pack.
                bool sameSlot = false;
                try
                {
                    var sd = Singleton<SaveDataContainer>.Instance;
                    sameSlot = sd != null && sd.GetCurrentSlot() == slot;
                }
                catch { }
                bool sameVariant = true;
                if (mode == MODE_ENDLESS && !string.IsNullOrEmpty(endlessVariant))
                    sameVariant = CurrentEndlessVariantName() == endlessVariant;
                // v1.2.3: the host's GameMode (campaign / DLC pack) must match too —
                // a DLC campaign uses its own save prefix / airbase scene / crew size.
                string curPrefix = "";
                try
                {
                    var gf = Singleton<GameFlow>.Instance;
                    if (gf != null && gf.GetGameMode() != null) curPrefix = gf.GetGameMode().GetSaveDataPrefix();
                }
                catch { }
                bool sameGameMode = string.IsNullOrEmpty(prefix) || curPrefix == prefix;
                if (!forceReload && IsInAirbaseScene() && ModeMatches(mode) && sameSlot && sameVariant && sameGameMode) return;
                if (forceReload || (mode == MODE_ENDLESS && !sameVariant) || !sameGameMode)
                    CoopPlugin.Log.LogInfo("Airbase reload requested by host (slot=" + slot + ", saveBytes="
                        + (saveJson != null ? saveJson.Length : 0)
                        + (mode == MODE_ENDLESS ? ", variant=" + endlessVariant : "")
                        + (!sameGameMode ? ", prefix=" + prefix : "") + ")");

                // v1.2.3: switch the guest's GameMode to the host's (DLC campaign /
                // DLC endless pack). Must happen BEFORE writing/loading the save.
                ApplyGameModeForPrefix(prefix);

                // Write the host's save JSON so we load identical config.
                if (!string.IsNullOrEmpty(saveJson))
                {
                    try { FileSystem.WriteAllText(prefix + slot + ".dat", saveJson); }
                    catch { }
                }

                if (mode == MODE_ENDLESS)
                {
                    CoopPlugin.MarkStep("applyAirbase:EnterEndlessAirbase");
                    SessionFollow.Run(() => EnterEndlessAirbase(slot, endlessVariant));
                }
                else
                {
                    // Standard campaign: LoadGame(slot) loads the airbase.
                    // v1.2.0: wrap the flow call in SessionFollow.Run here too — this
                    // method is called from TickMissionFollow (the deferred follow)
                    // where SessionHooks.Following is FALSE, so the guest's own
                    // "host-only" intercept (P_GameFlow_LoadGame) would block it.
                    if (FileSystem.Exists(prefix + slot + ".dat"))
                    {
                        CoopPlugin.MarkStep("applyAirbase:LoadGame slot=" + slot);
                        SessionFollow.Run(() => Singleton<GameFlow>.Instance.LoadGame(slot));
                    }
                    else
                        CoopPlugin.Log.LogWarning("ApplyAirbase: save file missing (" + prefix + slot
                            + ".dat) and host sent no save JSON — cannot load the airbase.");
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("ApplyAirbase failed: " + e.Message); }
        }

        private static bool ApplyMission(byte mode, string missionRef)
        {
            try
            {
                if (IsInMissionScene()) return false;

                if (mode == MODE_ENDLESS)
                {
                    // v1.2.2: prefer the host's mission reference when it resolves,
                    // else the (variant-synced) endless variant's mission.
                    var mission = FindMission(missionRef);
                    if (mission == null)
                    {
                        var variant = Singleton<EndlessModeGameFlow>.Instance.GetCurrentEndlessMode();
                        mission = variant != null ? variant.GetCampaignMission() : null;
                    }
                    if (mission != null)
                    {
                        // v1.2.0: MUST run as a follow — TickMissionFollow calls this
                        // without SessionHooks.Following, and P_GameFlow_GoToMission
                        // blocks guests that are not following (the guest's own
                        // mission follow was being blocked by its own intercept).
                        CoopPlugin.MarkStep("applyMission:GoToMission endless ref=" + (mission.m_missionReferenceName ?? ""));
                        SessionFollow.Run(() => Singleton<GameFlow>.Instance.GoToMission(mission));
                        return true;
                    }
                }
                else
                {
                    var mission = FindMission(missionRef);
                    // v1.2.7: the tutorial mission a host enters right after New Game
                    // is a synthetic CampaignMission ("FIRST_MISSION") that is NOT in
                    // the campaign list. Rebuild the same object on the guest from
                    // GameFlow.m_initialMission / m_initialMissionBombLoadConfig.
                    if (mission == null && missionRef == "FIRST_MISSION")
                    {
                        mission = BuildFirstMission();
                        if (mission != null)
                            CoopPlugin.Log.LogInfo("MissionFollow: built tutorial mission 'FIRST_MISSION' for guest");
                    }
                    if (mission != null)
                    {
                        CoopPlugin.MarkStep("applyMission:GoToMission ref=" + (mission.m_missionReferenceName ?? ""));
                        SessionFollow.Run(() => Singleton<GameFlow>.Instance.GoToMission(mission));
                        return true;
                    }
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("ApplyMission failed: " + e.Message); }
            return false;
        }

        /// <summary>
        /// v1.2.7: rebuild GameFlow.StartNewGame's synthetic first/tutorial mission
        /// (same fields: m_level = m_initialMission, ref "FIRST_MISSION",
        /// title "mission_first_mission_name", m_bombLoadConfig =
        /// m_initialMissionBombLoadConfig, reward 1500, training = true).
        /// </summary>
        private static CampaignStructure.CampaignMission BuildFirstMission()
        {
            try
            {
                var gf = Singleton<GameFlow>.Instance;
                if (gf == null) return null;
                var fLevel = AccessTools.Field(typeof(GameFlow), "m_initialMission");
                var fBomb = AccessTools.Field(typeof(GameFlow), "m_initialMissionBombLoadConfig");
                var level = fLevel != null ? fLevel.GetValue(gf) as LevelDescription : null;
                if (level == null) return null;
                var bombCfg = fBomb != null ? fBomb.GetValue(gf) as BombLoadConfig : null;

                var cm = new CampaignStructure.CampaignMission();
                cm.m_level = level;
                cm.m_missionReferenceName = "FIRST_MISSION";
                cm.m_titleNamedText = "mission_first_mission_name";
                cm.m_bombLoadConfig = bombCfg;
                cm.m_totalMoneyReward = 1500;
                cm.m_isTrainingMission = true;
                return cm;
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("BuildFirstMission failed: " + e.Message);
                return null;
            }
        }

        /// <summary>Bring the guest into the endless-mode airbase.</summary>
        private static void EnterEndlessAirbase(int slot, string variantName = "")
        {
            try
            {
                // Switch to the endless GameMode (fallback only — ApplyAirbase already
                // resolved the host's exact GameMode by save prefix, which for a DLC
                // endless pack is NOT the default endless mode).
                bool alreadyEndless = false;
                try
                {
                    var gf = Singleton<GameFlow>.Instance;
                    alreadyEndless = gf != null && gf.GetGameMode() != null && gf.GetGameMode().UseEndlessDifficulty();
                }
                catch { }
                if (!alreadyEndless)
                {
                    GameMode endlessGm = GetEndlessGameMode();
                    if (endlessGm != null)
                        Singleton<GameFlow>.Instance.SetGameMode(endlessGm);
                }

                // v1.2.2: select the host's endless variant BEFORE ResetEndlessMode so
                // the preset loadout / mission match the host's pack.
                ApplyEndlessVariant(variantName);

                // Load the (host-synced) save slot 0.
                if (Singleton<SaveDataContainer>.Instance.Exists(slot))
                    Singleton<SaveDataContainer>.Instance.Load(slot);
                else
                    Singleton<SaveDataContainer>.Instance.New(slot, true, true);

                Singleton<EndlessModeGameFlow>.Instance.ResetEndlessMode();
                SessionFollow.Run(() => Singleton<GameFlow>.Instance.GoToAirbaseBasic());
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("EnterEndlessAirbase failed: " + e.Message); }
        }

        private static GameMode GetEndlessGameMode()
        {
            try
            {
                var ss = UnityEngine.Object.FindObjectOfType<StartScreen>();
                if (ss != null)
                {
                    var field = AccessTools.Field(typeof(StartScreen), "m_gameModeEndless");
                    if (field != null) return (GameMode)field.GetValue(ss);
                }
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------------
        // world/flow helpers
        // ------------------------------------------------------------------

        /// <summary>Scenes that appear only during a transition and carry no
        /// gameplay meaning. Never broadcast them, never act on them.</summary>
        public static bool IsTransientScene(string scene)
        {
            if (string.IsNullOrEmpty(scene)) return true;
            return scene.Contains("Repooling")
                || scene.Contains("AsyncLoad")
                || scene.Contains("Loading");
        }

        /// <summary>
        /// v1.2.4: true when the guest is in a mission OR an airbase scene.
        /// Previously this returned GameFlow.GetIsInMissionProbable(), which is just
        /// GameFlow.m_isInMission — TRUE ONLY IN MISSIONS (LoadGame / GoToAirbaseBasic
        /// set it false). Consequence: when the host quit to the main menu while the
        /// guest was in the AIRBASE, ApplyMenu saw false and did nothing, so the guest
        /// stayed in the airbase (and, e.g., never picked up a New Game started on the
        /// same save slot because ApplyAirbase then saw "same slot, already in airbase"
        /// and skipped the reload). Scene-based check fixes the follow-to-menu.
        /// </summary>
        public static bool IsInMissionOrAirbase()
        {
            try { return IsInMissionScene() || IsInAirbaseScene(); }
            catch { return false; }
        }

        public static bool IsInMissionScene()
        {
            try { return SceneManager.GetActiveScene().name.Contains("Mission"); }
            catch { return false; }
        }

        public static bool IsInAirbaseScene()
        {
            try
            {
                string s = SceneManager.GetActiveScene().name;
                return s.Contains("Airbase") || s.Contains("Hangar");
            }
            catch { return false; }
        }

        /// <summary>True while GameFlow's LoadLevel coroutine owns the scene.
        /// Starting another load while this is true creates the reload loop.</summary>
        public static bool IsLoading()
        {
            try
            {
                var g = Singleton<GameFlow>.Instance;
                return g != null && g.IsLoading();
            }
            catch { return false; }
        }

        private static bool ModeMatches(byte mode)
        {
            try
            {
                bool endless = Singleton<GameFlow>.Instance.GetGameMode().UseEndlessDifficulty();
                return (mode == MODE_ENDLESS) == endless;
            }
            catch { return true; }
        }

        public static CampaignStructure.CampaignMission FindMission(string missionRef)
        {
            try
            {
                if (string.IsNullOrEmpty(missionRef)) return null;
                var cs = Singleton<GameFlow>.Instance.GetCampaign();
                var found = FindMissionIn(cs, missionRef);
                if (found != null) return found;

                // v1.6.0: DLC add-on campaigns (USAAF / Secret Weapons) are NOT part of the
                // current GameMode's campaign. They are separate DLCExpansionCampaign assets
                // (asset "CAMPAIGN_<bundle>" inside the DLC bundle) shown as extra tabs in the
                // airbase briefing screen. The host can start a mission from one of them
                // while still using the standard GameMode/save prefix, so the old lookup in
                // GetCampaign() never found it on the guest -> the guest stayed in the airbase
                // while the host flew the DLC mission.
                // Prefer the expansion the host last selected in the briefing screen (that
                // choice is saved in the shared save JSON), then try every installed DLC.
                string preferred = "";
                try { preferred = Singleton<SaveDataContainer>.Instance.Get().GetLastDLCCampaignSelected() ?? ""; } catch { }
                var dlc = Singleton<DLCManager>.Instance;
                var installed = dlc != null ? dlc.GetCurrentInstalledDLCs() : null;
                if (installed == null) return null;
                if (!string.IsNullOrEmpty(preferred))
                {
                    var ex = LoadExpansion(dlc, installed, preferred);
                    found = FindMissionInExpansion(ex, missionRef);
                    if (found != null) { LogDlcMission(missionRef, preferred); return found; }
                }
                for (int i = 0; i < installed.Count; i++)
                {
                    string name = installed[i];
                    if (name == preferred) continue;
                    var ex = LoadExpansion(dlc, installed, name);
                    found = FindMissionInExpansion(ex, missionRef);
                    if (found != null) { LogDlcMission(missionRef, name); return found; }
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("FindMission failed: " + e.Message); }
            return null;
        }

        private static CampaignStructure.CampaignMission FindMissionIn(CampaignStructure cs, string missionRef)
        {
            try
            {
                if (cs == null) return null;
                var all = cs.GetAllMissions();
                if (all == null) return null;
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].m_missionReferenceName == missionRef) return all[i];
            }
            catch { }
            return null;
        }

        private static DLCExpansionCampaign LoadExpansion(DLCManager dlc, List<string> installed, string bundleName)
        {
            try
            {
                if (dlc == null || installed == null || string.IsNullOrEmpty(bundleName)) return null;
                if (!installed.Contains(bundleName)) return null;
                return dlc.LoadAssetFromBundle<DLCExpansionCampaign>(bundleName, "CAMPAIGN_" + bundleName);
            }
            catch { return null; }
        }

        /// <summary>A DLC expansion carries up to three campaign structures: the add-on
        /// campaign itself, plus (for DLC GameModes) the campaign of its standard /
        /// endless GameMode. Search all of them.</summary>
        private static CampaignStructure.CampaignMission FindMissionInExpansion(DLCExpansionCampaign ex, string missionRef)
        {
            if (ex == null) return null;
            try
            {
                var m = FindMissionIn(ex.GetCampaign(), missionRef);
                if (m != null) return m;
            }
            catch { }
            try
            {
                var gm = ex.GetGameMode();
                var m = gm != null ? FindMissionIn(gm.GetCampaign(), missionRef) : null;
                if (m != null) return m;
            }
            catch { }
            try
            {
                var em = ex.GetEndlessGameMode();
                var m = em != null ? FindMissionIn(em.GetCampaign(), missionRef) : null;
                if (m != null) return m;
            }
            catch { }
            return null;
        }

        private static string _lastDlcMissionLog = "";

        private static void LogDlcMission(string missionRef, string bundleName)
        {
            try
            {
                string key = missionRef + "@" + bundleName;
                if (key == _lastDlcMissionLog) return;
                _lastDlcMissionLog = key;
                CoopPlugin.Log.LogInfo("DLC mission resolved: ref=" + missionRef + " from DLC '" + bundleName + "' (add-on campaign)");
            }
            catch { }
        }
    }
}
