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

    [HarmonyPatch(typeof(GameFlow), "GoToMission", new[] { typeof(CampaignStructure.CampaignMission) })]
    internal static class P_GameFlow_GoToMission
    {
        static bool Prefix(CampaignStructure.CampaignMission campaignMission)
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
}
