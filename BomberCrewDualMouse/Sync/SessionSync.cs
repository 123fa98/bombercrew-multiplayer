using System;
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
        public static int DuplicateIgnored;
        public static int MissionSkipped;

        // ------------------------------------------------------------------
        // host: publish current scene state
        // ------------------------------------------------------------------

        public static void PublishFromScene()
        {
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsHost) return;

            byte[] payload = BuildFromScene();
            if (payload == null) return;
            plugin.SendSession(payload);       // broadcast: everyone follows a scene change
            HostSent++;
            CoopPlugin.Log.LogInfo("Session published: scene=" + SceneNameForLog());
        }

        /// <summary>
        /// Build the current session snapshot WITHOUT sending it. Used for a late
        /// joiner: only that one guest may receive it, because replaying a session
        /// on guests already in flight would run LoadGame and pull them back to the
        /// airbase. Returns null for transient/loading scenes.
        /// </summary>
        public static byte[] BuildFromScene()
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
        // guest: apply a session snapshot
        // ------------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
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

                Phase = phase;
                Mode = mode;
                Slot = slot;
                MissionRef = missionRef;

                // v1.0.1: this guard used to be a comment only. Without it every
                // redundant phase=2 snapshot restarted a full level load.
                if (_hasApplied
                    && _lastPhase == phase && _lastMode == mode
                    && _lastSlot == slot && _lastMissionRef == (missionRef ?? ""))
                {
                    DuplicateIgnored++;
                    if (DuplicateIgnored <= 3)
                        CoopPlugin.Log.LogInfo("Session ignored (duplicate phase=" + phase
                            + " slot=" + slot + " missionRef=" + (missionRef ?? "") + ")");
                    return;
                }
                _hasApplied = true;
                _lastPhase = phase;
                _lastMode = mode;
                _lastSlot = slot;
                _lastMissionRef = missionRef ?? "";

                CoopPlugin.Log.LogInfo("Session received: phase=" + phase + " mode=" + mode + " slot=" + slot);

                SessionFollow.Run(() =>
                {
                    switch (phase)
                    {
                        case PHASE_MENU:
                            ApplyMenu();
                            break;
                        case PHASE_AIRBASE:
                            ApplyAirbase(mode, slot, prefix, saveJson);
                            break;
                        case PHASE_MISSION:
                            // v1.0.1: NEVER pull a guest that is already in the
                            // mission back through the airbase. LoadGame +
                            // GoToMission used to start two LoadLevel coroutines
                            // in one frame; GameFlow serialises them with
                            // m_isLoadingLevel, and each one ends with
                            // SetPaused(false) - which also broke ESC pause.
                            if (IsInMissionScene() || IsLoading())
                            {
                                MissionSkipped++;
                                if (MissionSkipped <= 3)
                                    CoopPlugin.Log.LogInfo("Session phase=2 skipped (guest already in mission / level loading).");
                                break;
                            }
                            if (!IsInAirbaseScene())
                                ApplyAirbase(mode, slot, prefix, saveJson);
                            ApplyMission(mode, missionRef);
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

        private static void ApplyMenu()
        {
            try
            {
                if (IsInMissionOrAirbase())
                    Singleton<GameFlow>.Instance.ReturnToMainMenu();
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("ApplyMenu failed: " + e.Message); }
        }

        private static void ApplyAirbase(byte mode, int slot, string prefix, string saveJson)
        {
            if (slot < 0) return;
            try
            {
                // Already in the correct airbase? then just refresh config (no-op).
                if (IsInAirbaseScene() && ModeMatches(mode)) return;

                // Write the host's save JSON so we load identical config.
                if (!string.IsNullOrEmpty(saveJson))
                {
                    try { FileSystem.WriteAllText(prefix + slot + ".dat", saveJson); }
                    catch { }
                }

                if (mode == MODE_ENDLESS)
                {
                    EnterEndlessAirbase(slot);
                }
                else
                {
                    // Standard campaign: LoadGame(slot) loads the airbase.
                    if (FileSystem.Exists(prefix + slot + ".dat"))
                        Singleton<GameFlow>.Instance.LoadGame(slot);
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("ApplyAirbase failed: " + e.Message); }
        }

        private static void ApplyMission(byte mode, string missionRef)
        {
            try
            {
                if (IsInMissionScene()) return;

                if (mode == MODE_ENDLESS)
                {
                    var mission = Singleton<EndlessModeGameFlow>.Instance.GetCurrentEndlessMode().GetCampaignMission();
                    if (mission != null)
                        Singleton<GameFlow>.Instance.GoToMission(mission);
                }
                else
                {
                    var mission = FindMission(missionRef);
                    if (mission != null)
                        Singleton<GameFlow>.Instance.GoToMission(mission);
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("ApplyMission failed: " + e.Message); }
        }

        /// <summary>Bring the guest into the endless-mode airbase.</summary>
        private static void EnterEndlessAirbase(int slot)
        {
            try
            {
                // Switch to the endless GameMode. The StartScreen holds the reference.
                GameMode endlessGm = GetEndlessGameMode();
                if (endlessGm != null)
                    Singleton<GameFlow>.Instance.SetGameMode(endlessGm);

                // Load the (host-synced) save slot 0.
                if (Singleton<SaveDataContainer>.Instance.Exists(slot))
                    Singleton<SaveDataContainer>.Instance.Load(slot);
                else
                    Singleton<SaveDataContainer>.Instance.New(slot, true, true);

                Singleton<EndlessModeGameFlow>.Instance.ResetEndlessMode();
                Singleton<GameFlow>.Instance.GoToAirbaseBasic();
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

        public static bool IsInMissionOrAirbase()
        {
            try
            {
                var g = Singleton<GameFlow>.Instance;
                return g != null && g.GetIsInMissionProbable();
            }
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
                if (cs != null)
                {
                    var all = cs.GetAllMissions();
                    for (int i = 0; i < all.Length; i++)
                        if (all[i].m_missionReferenceName == missionRef)
                            return all[i];
                }
            }
            catch { }
            return null;
        }
    }
}
