using System;
using BomberCrewCommon;
using HarmonyLib;
using Rewired;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Coop
{
    /// <summary>
    /// ESC / pause repair (v1.0).
    ///
    /// Why the original key stopped working in co-op:
    ///   MainActionButtonMonitor.DoPress walks its listener list backwards and stops
    ///   at the FIRST listener returning true. ContextControl registers its pause
    ///   listener early; station panels, popups and UI objects left behind by a
    ///   replayed remote click register later and swallow the Start press, so
    ///   ContextControl.TryPause() is never reached. TryPause itself also bails
    ///   out when m_inputLockedCounter != 0.
    ///
    /// Why the v0.9 fallback did not reliably fix it:
    ///   * it lived in CoopPlugin.Update, after several sync ticks - one throwing
    ///     tick skipped the whole pause handler for that frame;
    ///   * it required IsOnline;
    ///   * it watched only Input.GetKeyDown(Escape), not the Rewired action the
    ///     game actually uses;
    ///   * it waited 0.25 s and then treated "UIPopupManager.IsCurrentlyShowingPopup"
    ///     as "the game handled it" - a stale, unrelated popup (or a stuck queue)
    ///     makes that true forever, so the fallback returned without doing anything.
    ///
    /// This version runs as a postfix on MainActionButtonMonitor.Update (same frame,
    /// same input source as the game), accepts both Unity Escape and the Rewired
    /// Start action, and judges success ONLY by GameFlow.IsPaused(). It never calls
    /// SetPaused(true) on its own, because InMissionPauseMenu.OnEnable does that
    /// (and OnDisable unpauses) - forcing timeScale=0 without a menu would trap the
    /// player in a frozen, menu-less game.
    /// </summary>
    internal static class PauseFix
    {
        /// <summary>Rewired action id 21 = "Start" (the game's pause key).</summary>
        private const int StartActionId = 21;

        private static float _nextAllowedTime;
        private static int _openPending;      // frames until forced pause
        private static int _closePending;     // frames until forced resume
        private static int _verifyPending;    // frames until we check it worked
        private static int _attempts;
        private static int _logCount;

        /// <summary>Called once per frame, right after the game's own button monitor.</summary>
        public static void OnFrame()
        {
            try
            {
                if (!IsGameplayScene())
                {
                    _openPending = 0;
                    _closePending = 0;
                    _verifyPending = 0;
                    return;
                }

                bool esc = Input.GetKeyDown(KeyCode.Escape);
                try
                {
                    Player player = ReInput.players.GetPlayer(0);
                    if (player != null)
                        esc |= player.GetButtonDown(StartActionId)
                            || player.GetButtonUp(StartActionId);
                }
                catch { }

                float now = Time.unscaledTime;
                if (esc && now >= _nextAllowedTime)
                {
                    // A physical press produces GetButtonDown and later GetButtonUp;
                    // the cooldown keeps it to ONE logical press.
                    _nextAllowedTime = now + 0.35f;
                    if (IsPaused())
                    {
                        _closePending = 2;       // give the pause menu's own listener a chance
                        _openPending = 0;
                    }
                    else
                    {
                        _openPending = 2;         // give the native path a couple of frames
                        _closePending = 0;
                        _verifyPending = 0;
                        _attempts = 0;
                    }
                }

                if (_openPending > 0 && --_openPending == 0) ForcePause();
                if (_closePending > 0 && --_closePending == 0) ForceResume();
                if (_verifyPending > 0 && --_verifyPending == 0) VerifyPause();
            }
            catch (Exception e)
            {
                Warn("frame error: " + e.Message);
            }
        }

        // ------------------------------------------------------------------
        // state helpers
        // ------------------------------------------------------------------

        private static bool IsGameplayScene()
        {
            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }
            if (scene.Contains("Mission") || scene.Contains("Airbase") || scene.Contains("Hangar"))
                return true;
            // ContextControl only exists in the playable scenes (mission / airbase),
            // never in the front-end menus.
            try { return Singleton<ContextControl>.Instance != null; } catch { return false; }
        }

        private static bool IsPaused()
        {
            try { return Singleton<GameFlow>.Instance.IsPaused(); } catch { return false; }
        }

        private static bool IsPauseMenuShown()
        {
            try
            {
                var mgr = Singleton<UIPopupManager>.Instance;
                return mgr != null && mgr.ActivePopup != null
                    && mgr.ActivePopup.GetComponent<InMissionPauseMenu>() != null;
            }
            catch { return false; }
        }

        private static bool AnyPopup()
        {
            try
            {
                var mgr = Singleton<UIPopupManager>.Instance;
                return mgr != null && mgr.IsCurrentlyShowingPopup;
            }
            catch { return false; }
        }

        private static int ListenerCount()
        {
            try
            {
                var m = Singleton<MainActionButtonMonitor>.Instance;
                return m != null ? m.m_currentListeners.Count : -1;
            }
            catch { return -1; }
        }

        // ------------------------------------------------------------------
        // open the pause menu
        // ------------------------------------------------------------------

        private static void ForcePause()
        {
            if (IsPaused() || IsPauseMenuShown()) return;   // native path succeeded

            _attempts++;
            string detail = "";

            // 1) A stuck input lock makes ContextControl.TryPause() a no-op.
            try
            {
                var cc = Singleton<ContextControl>.Instance;
                if (cc != null)
                {
                    var f = AccessTools.Field(typeof(ContextControl), "m_inputLockedCounter");
                    if (f != null)
                    {
                        int lockCount = (int)f.GetValue(cc);
                        if (lockCount != 0)
                        {
                            f.SetValue(cc, 0);
                            detail += "inputLock=" + lockCount + "; ";
                        }
                    }
                }
            }
            catch { }

            // 2) A stale popup owns the popup slot, so DisplayPopup would only
            //    enqueue behind it and never become active (never SetPaused(true)).
            bool hadPopup = AnyPopup();
            if (hadPopup)
            {
                try
                {
                    var mgr = Singleton<UIPopupManager>.Instance;
                    mgr.CanDismissPopup(true);
                    mgr.DismissCurrentPopup();
                    detail += "cleared stale popup; ";
                }
                catch { }
            }

            // 3) Show the real pause menu. Its OnEnable does SetPaused(true) and
            //    OnDisable does SetPaused(false), so we must not fake the flag.
            GameObject prefab = null;
            try { prefab = Singleton<GameFlow>.Instance.GetPauseMenuPrefab(); } catch { }
            if (prefab != null)
            {
                try
                {
                    var mgr = Singleton<UIPopupManager>.Instance;
                    if (hadPopup) mgr.AddPopupToFrontOfQueue(prefab);
                    else mgr.DisplayPopup(prefab);
                }
                catch (Exception e) { detail += "DisplayPopup: " + e.Message + "; "; }
            }
            else detail += "no pause prefab; ";

            _verifyPending = 4;
            Info("ESC pause repair (attempt " + _attempts + "): " + detail
                + "listeners=" + ListenerCount() + ", popup=" + AnyPopup());
        }

        private static void VerifyPause()
        {
            if (IsPaused() || IsPauseMenuShown())
            {
                Info("ESC pause confirmed (GameFlow.IsPaused=" + IsPaused() + ").");
                return;
            }
            if (_attempts >= 2)
            {
                CoopPlugin.Log.LogWarning("ESC pause still blocked: paused=false, popup="
                    + AnyPopup() + ", pauseMenu=" + IsPauseMenuShown()
                    + ", listeners=" + ListenerCount()
                    + ". Send BepInEx/LogOutput.log for diagnosis.");
                return;
            }
            // One more attempt: a second stale popup may still be in the queue.
            _openPending = 1;
        }

        // ------------------------------------------------------------------
        // close the pause menu (ESC while paused)
        // ------------------------------------------------------------------

        private static void ForceResume()
        {
            if (!IsPaused() || !IsPauseMenuShown()) return;   // game already handled it
            try
            {
                var mgr = Singleton<UIPopupManager>.Instance;
                mgr.CanDismissPopup(true);
                mgr.DismissCurrentPopup();
                Info("ESC resume repair: dismissed pause menu (native listener was blocked).");
            }
            catch (Exception e)
            {
                Warn("resume repair failed: " + e.Message);
            }
        }

        // ------------------------------------------------------------------
        // logging
        // ------------------------------------------------------------------

        private static void Info(string msg)
        {
            if (_logCount++ < 8 && CoopPlugin.Log != null)
                CoopPlugin.Log.LogInfo("PauseFix " + msg);
        }

        private static void Warn(string msg)
        {
            if (_logCount++ < 8 && CoopPlugin.Log != null)
                CoopPlugin.Log.LogWarning("PauseFix " + msg);
        }
    }

    /// <summary>
    /// Drive the repair from the same Update that reads Rewired input. A postfix
    /// here is independent of CoopPlugin.Update and runs even while timeScale = 0.
    /// </summary>
    [HarmonyPatch(typeof(MainActionButtonMonitor), "Update")]
    internal static class P_MainActionButtonMonitor_Update
    {
        static void Postfix()
        {
            PauseFix.OnFrame();
        }
    }
}
