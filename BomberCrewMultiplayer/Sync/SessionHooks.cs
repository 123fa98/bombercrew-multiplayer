using System;
using BomberCrewCommon;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Coop
{
    /// <summary>
    /// Session-flow hooks (v0.5).
    ///
    /// Host (authority): whenever a scene loads or a mission starts, we broadcast a
    /// session snapshot so the guest can follow. Guest (follower): blocked from
    /// independently starting a mission or changing the flow; only the host starts.
    /// </summary>
    internal static class SessionHooks
    {
        /// <summary>True on the guest while we are programmatically following the host
        /// (prevents re-entrant capture of our own follow-up actions).</summary>
        public static bool Following;

        public static bool IsHost()
        {
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null) return false;
            return plugin.IsHost;
        }

        public static bool IsGuest()
        {
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null) return false;
            return plugin.IsGuest;
        }
    }

    /// <summary>Wrap a guest-side programmatic flow action so Harmony prefixes
    /// don't block it and don't re-capture it.</summary>
    internal static class SessionFollow
    {
        public static void Run(Action action)
        {
            bool was = SessionHooks.Following;
            SessionHooks.Following = true;
            try { action(); }
            finally { SessionHooks.Following = was; }
        }
    }

    // ------------------------------------------------------------------
    // Host capture: scene loaded -> publish session state (covers airbase/mission).
    // Patched on CoopPlugin because Unity's OnLevelWasLoaded is the reliable hook.
    // ------------------------------------------------------------------

    [HarmonyPatch(typeof(GameFlow), "LoadGame")]
    internal static class P_GameFlow_LoadGame
    {
        static bool Prefix(int saveIndex)
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from LoadGame (host-only).");
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    // v1.2.7: patch the 2-argument overload GoToMission(mission, fromAirbase).
    // GameFlow.GoToMission(mission) just forwards to it, so this one hook covers
    // BriefingScreen / EndlessBriefingScreen AND StartNewGame's direct
    // GoToMission(campaignMission, fromAirbase: false) — the tutorial mission
    // ("FIRST_MISSION") a host enters right after clicking New Game. Before this,
    // that call path bypassed the postfix, so MissionRef stayed stale/empty and the
    // guest could not resolve the mission ("GoToMission did not take").
    [HarmonyPatch(typeof(GameFlow), "GoToMission",
        new[] { typeof(CampaignStructure.CampaignMission), typeof(bool) })]
    internal static class P_GameFlow_GoToMission
    {
        static bool Prefix(CampaignStructure.CampaignMission campaignMission, bool fromAirbase)
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from GoToMission (host-only).");
                    return false;
                }
            }
            catch { }
            return true;
        }

        static void Postfix(CampaignStructure.CampaignMission campaignMission)
        {
            try
            {
                if (!SessionHooks.IsHost()) return;
                if (campaignMission != null)
                    SessionSync.MissionRef = campaignMission.m_missionReferenceName;
                // The actual scene switch happens async; publish when scene loads.
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(GameFlow), "StartNewGame")]
    internal static class P_GameFlow_StartNewGame
    {
        static bool Prefix(int saveIndex)
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from StartNewGame (host-only).");
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameFlow), "StartNewGameSkip")]
    internal static class P_GameFlow_StartNewGameSkip
    {
        static bool Prefix(int saveIndex)
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from StartNewGameSkip (host-only).");
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameFlow), "GoToAirbaseBasic")]
    internal static class P_GameFlow_GoToAirbaseBasic
    {
        static bool Prefix()
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from GoToAirbaseBasic (host-only).");
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    /// <summary>
    /// v1.1.4: "quit to main menu" is a host-driven flow too. A guest pressing
    /// quit-to-menu in the airbase (AirbaseMainMenuPopup / pause menu options)
    /// used to fall back to the menu and then get yanked back into the airbase by
    /// the host's next phase=1 snapshot — a confusing double load. Block it on the
    /// guest instead (the host still uses it natively; a guest leaves the session
    /// via the F8 panel "断开连接").
    /// </summary>
    [HarmonyPatch(typeof(GameFlow), "ReturnToMainMenu")]
    internal static class P_GameFlow_ReturnToMainMenu
    {
        static bool Prefix()
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from ReturnToMainMenu (host-only).");
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    /// <summary>
    /// v1.1.3: the end-of-mission transition is host-driven too. Both machines run
    /// MissionFinishCriteria; if both call ToDebrief independently the two airbase
    /// loads race with the host's session snapshot and the two debrief settlements
    /// produce different saves. The guest is blocked here; it follows the host's
    /// phase=1 snapshot (airbase) and then the host's "reload airbase" snapshot
    /// after the host's debrief settlement (see DebriefingScreen.OnExitClick).
    /// Note: MissionFinishCriteria.EndMission() still runs on the guest, so the
    /// guest's MissionLog is finalized (landing state, crew positions, …).
    /// </summary>
    [HarmonyPatch(typeof(GameFlow), "ToDebrief")]
    internal static class P_GameFlow_ToDebrief
    {
        static bool Prefix()
        {
            try
            {
                if (SessionHooks.IsGuest() && !SessionHooks.Following)
                {
                    CoopPlugin.Log.LogInfo("Guest blocked from ToDebrief (host-driven).");
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    /// <summary>
    /// v1.1.3: host's debrief settlement finished (SaveDataContainer.Save() has
    /// written the post-debrief save inside OnExitClick) — push it to the guests
    /// and ask them to reload the airbase from it.
    /// </summary>
    [HarmonyPatch(typeof(DebriefingScreen), "OnExitClick")]
    internal static class P_DebriefingScreen_OnExitClick
    {
        static void Postfix()
        {
            try
            {
                if (!SessionHooks.IsHost()) return;
                SessionSync.PublishAfterDebrief();
            }
            catch { }
        }
    }

    /// <summary>
    /// v1.1.5: the endless-mode debrief screen is a different class
    /// (EndlessDebriefingScreen.OnExitDebrief). Its exit applies the settlement
    /// (EndlessResurrectCrewmen / SetCleared / ClearEndlessModeScore) but does NOT
    /// write the save file itself. On the host we persist the in-memory save first
    /// and then ask guests to reload the airbase from it — the same convergence
    /// as the standard debrief (v1.1.3), so endless mode also ends in lockstep.
    /// </summary>
    [HarmonyPatch(typeof(EndlessDebriefingScreen), "OnExitDebrief")]
    internal static class P_EndlessDebriefingScreen_OnExitDebrief
    {
        static void Postfix()
        {
            try
            {
                if (!SessionHooks.IsHost()) return;
                try { Singleton<SaveDataContainer>.Instance.Save(); } catch { }
                SessionSync.PublishAfterDebrief();
            }
            catch { }
        }
    }
}
