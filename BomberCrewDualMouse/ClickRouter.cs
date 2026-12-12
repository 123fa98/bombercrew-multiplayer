using System;
using System.Reflection;
using BomberCrewCommon;
using DualMouse;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// Shared click routing: find the game's tk2dUIItem under a screen position and
    /// dispatch a synthetic click through the game's own handlers, with the
    /// selected crewman / screen position temporarily swapped for the given player.
    /// </summary>
    internal static class ClickRouter
    {
        private static FieldInfo _ccSelectedField;
        private static bool _fieldResolved;

        private static FieldInfo CcSelectedField
        {
            get
            {
                if (!_fieldResolved)
                {
                    _fieldResolved = true;
                    try { _ccSelectedField = AccessTools.Field(typeof(ContextControl), "m_currentlySelectedCrewman"); }
                    catch (Exception e) { CoopPlugin.Log.LogWarning($"Field lookup failed: {e}"); }
                }
                return _ccSelectedField;
            }
        }

        public static tk2dUIItem FindUIItemAt(Vector2 unityPos)
        {
            tk2dUIItem best = null;
            float bestDist = float.MaxValue;

            Camera[] cams = Camera.allCameras;
            for (int i = 0; i < cams.Length; i++)
            {
                Camera cam = cams[i];
                if (cam == null || !cam.enabled || !cam.gameObject.activeInHierarchy)
                    continue;

                Ray ray;
                try { ray = cam.ScreenPointToRay(unityPos); }
                catch { continue; }

                RaycastHit[] hits = Physics.RaycastAll(ray, cam.farClipPlane);
                for (int j = 0; j < hits.Length; j++)
                {
                    Collider col = hits[j].collider;
                    if (col == null || !col.enabled)
                        continue;

                    tk2dUIItem ui = col.GetComponent<tk2dUIItem>();
                    if (ui == null)
                        ui = FindUIItemInParents(col.transform);
                    if (ui == null || !ui.enabled || !ui.gameObject.activeInHierarchy)
                        continue;

                    if (hits[j].distance < bestDist)
                    {
                        bestDist = hits[j].distance;
                        best = ui;
                    }
                }
            }
            return best;
        }

        public static tk2dUIItem FindUIItemInParents(Transform t)
        {
            Transform cur = t;
            while (cur != null)
            {
                tk2dUIItem ui = cur.GetComponent<tk2dUIItem>();
                if (ui != null)
                    return ui;
                cur = cur.parent;
            }
            return null;
        }

        public static CrewmanAvatar FindCrewmanAvatar(tk2dUIItem item)
        {
            CrewmanAvatar avatar = item.GetComponent<CrewmanAvatar>();
            if (avatar != null)
                return avatar;

            Transform cur = item.transform;
            while (cur != null)
            {
                CrewmanAvatar a = cur.GetComponent<CrewmanAvatar>();
                if (a != null && a.GetInteractionItem() == item)
                    return a;
                cur = cur.parent;
            }
            return null;
        }

        /// <summary>
        /// Fire a click on <paramref name="item"/> as if <paramref name="selected"/> were
        /// the currently selected crewman and the pointer were at <paramref name="unityPos"/>.
        /// </summary>
        public static void Dispatch(tk2dUIItem item, Vector2 unityPos, CrewmanAvatar selected)
        {
            ContextControl cc = null;
            try { cc = Singleton<ContextControl>.Instance; } catch { }
            if (cc == null || item == null) return;

            object saved = null;
            FieldInfo field = CcSelectedField;
            try
            {
                DualMouseState.DispatchingP2 = true;
                DualMouseState.P2UnityPos = unityPos;

                if (field != null)
                {
                    saved = field.GetValue(cc);
                    field.SetValue(cc, selected); // may be null
                }

                item.SimulateDown();
                item.SimulateUpClick();
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning($"Dispatch error: {e}");
            }
            finally
            {
                if (field != null)
                {
                    try { field.SetValue(cc, saved); } catch { }
                }
                DualMouseState.DispatchingP2 = false;
            }
        }

        public static string CrewmanName(CrewmanAvatar avatar)
        {
            try
            {
                var crewman = avatar.GetCrewman();
                if (crewman != null) return crewman.GetFullName();
            }
            catch { }
            return "组员";
        }
    }

    /// <summary>
    /// A pointer owner with its own selection — used for the remote (network) player
    /// and the local second mouse. Both can act simultaneously with the host player.
    /// </summary>
    internal class PointerPlayer
    {
        public string Name = "";
        public Vector2 Cursor;         // Unity screen coords (origin bottom-left)
        public bool HasCursor;
        public CrewmanAvatar Selected;

        public void SetSelected(CrewmanAvatar a)
        {
            if (Selected == a) return;
            if (Selected != null) { try { Selected.Deselect(); } catch { } }
            Selected = a;
        }

        public void Deselect()
        {
            if (Selected != null)
            {
                try { Selected.Deselect(); } catch { }
                Selected = null;
            }
        }

        /// <summary>Handle a left click at a Unity screen position.</summary>
        public void LeftClick(Vector2 unityPos)
        {
            tk2dUIItem item = ClickRouter.FindUIItemAt(unityPos);
            if (item == null) return;

            CrewmanAvatar avatar = ClickRouter.FindCrewmanAvatar(item);
            if (avatar != null)
            {
                bool ok = false;
                try { ok = avatar.IsSelectable() && avatar.Select(); } catch { }
                if (ok) SetSelected(avatar);
                return;
            }

            ClickRouter.Dispatch(item, unityPos, Selected);
        }
    }
}
