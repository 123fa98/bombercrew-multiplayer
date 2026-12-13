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
    /// Start action, and judges success ONLY by GameFlow.IsPaused().
    ///
    /// v1.0.1: "the menu is visible" is NOT proof of a pause. GameFlow.LoadLevelBase
    /// ends every level load with SetPaused(false); that coroutine uses
    /// WaitForSecondsRealtime so it keeps running at timeScale=0 and can silently
    /// un-pause the game behind a still-visible pause menu. GuardPause() therefore
    /// re-applies SetPaused(true) whenever the menu is active but IsPaused() is
    /// false, and the ESC/close path suppresses the guard for 0.6 s so a real
    /// resume is not re-paused. We still never freeze the game WITHOUT a menu.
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

        // v1.0.1 pause guard: the pause menu can be visible while the game keeps
        // running. GameFlow.LoadLevelBase ends every level load with SetPaused(false)
        // and that coroutine uses WaitForSecondsRealtime, so it keeps running even
        // at timeScale=0 and silently un-pauses the game behind the visible menu.
        private static float _suppressGuardUntil;
        private static float _nextMenuScan;
        private static InMissionPauseMenu _menu;
        private static int _guardFixes;

        /// <summary>How many times the freeze had to be restored (F8 / logs).</summary>
        public static int GuardFixes { get { return _guardFixes; } }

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
                    if (MenuOpen())
                    {
                        _closePending = 2;       // give the pause menu's own listener a chance
                        _openPending = 0;
                        // The player is CLOSING the menu. Suppress the pause guard
                        // long enough for OnDisable -> SetPaused(false) to land, or
                        // we would instantly re-pause a game they just resumed.
                        _suppressGuardUntil = now + 0.6f;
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
                GuardPause();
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

        /// <summary>True in co-op (host or guest). The pause menu then becomes
        /// view-only: it opens over a still-running simulation.</summary>
        private static bool IsOnline()
        {
            try { return CoopPlugin.Local != null && CoopPlugin.Local.IsOnline; } catch { return false; }
        }

        /// <summary>True when the pause menu is on screen OR the game is frozen.
        /// In co-op the game is never frozen, so this collapses to menu-visible.</summary>
        private static bool MenuOpen()
        {
            return IsPaused() || IsPauseMenuShown();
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
            if (IsPaused()) return;   // native path succeeded

            // v1.0.0 bug: IsPauseMenuShown() was treated as success. If the menu
            // is visible but timeScale is still 1 (a background level load called
            // SetPaused(false)), we must restore the freeze, NOT declare victory.
            if (IsPauseMenuShown())
            {
                if (IsOnline())
                {
                    // Co-op: menu on screen over a running game is the desired state.
                    _verifyPending = 0;
                    return;
                }
                ApplyPause(true);
                _verifyPending = 4;
                return;
            }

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

            // Co-op: after showing the menu, un-freeze the game (the menu's OnEnable
            // set timeScale=0; we want a view-only menu over a running simulation).
            if (IsOnline())
            {
                _verifyPending = 0;
                _suppressGuardUntil = Time.unscaledTime + 0.6f;
                try { Singleton<GameFlow>.Instance.SetPaused(false); }
                catch { }
                Info("co-op view-only pause menu opened (game kept running).");
                return;
            }

            _verifyPending = 4;
            Info("ESC pause repair (attempt " + _attempts + "): " + detail
                + "listeners=" + ListenerCount() + ", popup=" + AnyPopup());
        }

        private static void VerifyPause()
        {
            if (IsPaused())
            {
                Info("ESC pause confirmed (GameFlow.IsPaused=True, timeScale=" + Time.timeScale + ").");
                return;
            }
            if (IsPauseMenuShown())
            {
                if (IsOnline())
                {
                    // Co-op: view-only menu. Do not restore the freeze.
                    return;
                }
                // Menu is visible but the game is still running. Do NOT call this
                // success (v1.0.0 did); restore the freeze and keep verifying.
                ApplyPause(true);
                _verifyPending = 4;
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
            _suppressGuardUntil = Time.unscaledTime + 0.6f;

            if (IsOnline())
            {
                // Co-op: the game was never frozen, so the only thing to do is
                // dismiss the view-only menu (its OnDisable runs SetPaused(false),
                // a no-op here).
                if (!IsPauseMenuShown()) return;
                try
                {
                    var mgr = Singleton<UIPopupManager>.Instance;
                    mgr.CanDismissPopup(true);
                    mgr.DismissCurrentPopup();
                    Info("co-op view-only pause menu closed.");
                }
                catch (Exception e)
                {
                    Warn("resume repair failed: " + e.Message);
                }
                return;
            }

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
        // v1.0.1: keep the game frozen for as long as the pause menu is visible
        // ------------------------------------------------------------------

        /// <summary>
        /// Every frame (postfix on MainActionButtonMonitor.Update, which still runs
        /// at timeScale=0) verify that a visible pause menu really froze the game.
        /// GameFlow.LoadLevelBase calls SetPaused(false) at the end of each level
        /// load; because it uses WaitForSecondsRealtime, that coroutine completes
        /// even while paused and silently sets timeScale back to 1, leaving the
        /// menu on screen with the simulation still running.
        /// </summary>
        private static void GuardPause()
        {
            if (Time.unscaledTime < _suppressGuardUntil) return;

            // Cheap pre-filter: no popup at all -> no pause menu to guard.
            if (!AnyPopup()) { _menu = null; return; }

            if (_menu == null || !_menu.isActiveAndEnabled)
            {
                if (Time.unscaledTime < _nextMenuScan) return;
                _nextMenuScan = Time.unscaledTime + 0.15f;
                try { _menu = UnityEngine.Object.FindObjectOfType<InMissionPauseMenu>(); }
                catch { _menu = null; }
                if (_menu == null || !_menu.isActiveAndEnabled) return;
            }

            if (IsOnline())
            {
                // Co-op: the menu must NOT freeze the game. The menu's OnEnable set
                // SetPaused(true) (timeScale=0); keep undoing it so the mission keeps
                // running behind the view-only pause menu.
                if (!IsPaused()) return;
                ApplyResume(false);
                return;
            }

            if (IsPaused()) return;
            ApplyPause(false);
        }

        /// <summary>Restore GameFlow's paused flag (and timeScale=0). Idempotent.</summary>
        private static void ApplyPause(bool forceLog)
        {
            try
            {
                float before = Time.timeScale;
                Singleton<GameFlow>.Instance.SetPaused(true);
                _guardFixes++;
                if (forceLog || _guardFixes <= 3)
                    Info("restored pause (menu visible but running): timeScale "
                        + before + " -> " + Time.timeScale);
            }
            catch (Exception e)
            {
                Warn("SetPaused(true) failed: " + e.Message);
            }
        }

        /// <summary>Co-op: un-freeze the game while the view-only menu is visible.</summary>
        private static void ApplyResume(bool forceLog)
        {
            try
            {
                float before = Time.timeScale;
                Singleton<GameFlow>.Instance.SetPaused(false);
                if (forceLog || _guardFixes <= 3)
                    Info("co-op un-freeze (menu visible but paused): timeScale "
                        + before + " -> " + Time.timeScale);
            }
            catch (Exception e)
            {
                Warn("SetPaused(false) failed: " + e.Message);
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
