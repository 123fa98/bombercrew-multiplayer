using System;
using System.Reflection;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// Turns a click into a semantic command and replays it on the peer instance.
    /// Both instances run the same mission, so replaying the same click on the same
    /// object (identified by hierarchy path + bomber-local position) makes both games
    /// do exactly the same thing.
    /// </summary>
    internal static class CommandSync
    {
        public const byte KIND_CLICK = 1;

        /// <summary>True while a remote command is being replayed (suppresses re-capture).</summary>
        public static bool Applying;

        public static int Sent;
        public static int Applied;
        public static int Failed;

        private static FieldInfo _selectedField;
        private static FieldInfo _pressedField;
        private static bool _fieldResolved;

        public static FieldInfo SelectedField
        {
            get
            {
                if (!_fieldResolved)
                {
                    _fieldResolved = true;
                    try { _selectedField = AccessTools.Field(typeof(ContextControl), "m_currentlySelectedCrewman"); }
                    catch (Exception e) { CoopPlugin.Log.LogWarning("Selected field lookup failed: " + e.Message); }
                }
                return _selectedField;
            }
        }

        // ---------------------------------------------------------------
        // world helpers
        // ---------------------------------------------------------------

        public static GameObject Bomber()
        {
            try
            {
                var spawn = Singleton<BomberSpawn>.Instance;
                if (spawn == null) return null;
                var systems = spawn.GetBomberSystems();
                return systems != null ? systems.gameObject : null;
            }
            catch { return null; }
        }

        public static Camera GameplayCamera()
        {
            try
            {
                var bc = Singleton<BomberCamera>.Instance;
                if (bc != null)
                {
                    Camera c = bc.GetCamera();
                    if (c != null) return c;
                }
            }
            catch { }

            Camera main = null;
            try { main = Camera.main; } catch { }
            if (main != null) return main;

            var all = Camera.allCameras;
            for (int i = 0; i < all.Length; i++)
                if (all[i] != null && all[i].enabled) return all[i];
            return null;
        }

        public static int SelectedCrewIndex()
        {
            try
            {
                var cc = Singleton<ContextControl>.Instance;
                var field = SelectedField;
                if (cc == null || field == null) return 255;
                var avatar = field.GetValue(cc) as CrewmanAvatar;
                if (avatar == null) return 255;
                var spawner = Singleton<CrewSpawner>.Instance;
                if (spawner == null) return 255;
                int idx = spawner.GetIndexFromCrewman(avatar);
                return idx < 0 || idx > 250 ? (byte)255 : (byte)idx;
            }
            catch { return 255; }
        }

        // ---------------------------------------------------------------
        // capture (local player clicked something)
        //
        // A press must reach the peer exactly once, through the most reliable
        // channel available:
        //
        //  * If the game handler calls one of the semantically patched methods
        //    (drop bombs, gear, arm rack, gunner focus, ...), that command is the
        //    one to send: it does not depend on the peer having the same UI panel
        //    instantiated (station panels are created on demand and destroyed when
        //    you switch station, which is why panel clicks alone never synced).
        //
        //  * Otherwise the click itself is replayed by hierarchy path.
        //
        // Both are decided per press: CommandSync records the candidate click and
        // only sends it when no semantic command was raised during the handler.
        // ---------------------------------------------------------------

        internal static class ClickCapture
        {
            public static bool Active;
            public static byte[] Payload;
            public static int SemanticSent;
        }

        public static void BeginClickCapture(tk2dUIItem item)
        {
            ClickCapture.Active = false;
            ClickCapture.Payload = null;
            ClickCapture.SemanticSent = 0;

            if (Applying || item == null) return;

            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsOnline) return;

            // v1.0.1: while a level is loading the peer's station panels do not
            // exist yet. Capturing/replaying clicks in that window only produces
            // "Remote target not found" path failures and ghost actions.
            if (SessionSync.IsLoading()) return;

            GameObject bomber = Bomber();
            if (bomber == null) return;                             // not in a mission yet

            // Crew selection is local-only state; never replicate it or we would
            // hijack the other player's selection.
            if (ClickRouter.FindCrewmanAvatar(item) != null) return;

            bool worldObject = item.transform.IsChildOf(bomber.transform);
            bool panelButton = !worldObject && IsUnderStationPanel(item.transform);
            if (!worldObject && !panelButton) return;

            // The navigator course marker needs the real pointer position to build a
            // direction, which a replayed click cannot supply. It travels as its own
            // semantic command (KIND_NAV_MARK / KIND_NAV_CLEAR) instead.
            if (panelButton && IsNavigatorMarker(item)) return;

            bool hasHit = false;
            Vector3 local = Vector3.zero;

            if (worldObject)
            {
                Vector2 screenPos;
                try { screenPos = Singleton<UISelector>.Instance.GetScreenPosition(); }
                catch { screenPos = Input.mousePosition; }

                Camera cam = GameplayCamera();
                if (cam != null)
                {
                    Ray ray = cam.ScreenPointToRay(screenPos);
                    RaycastHit hit;
                    if (Physics.Raycast(ray, out hit, 8000f))
                    {
                        hasHit = true;
                        local = bomber.transform.InverseTransformPoint(hit.point);
                    }
                }
            }

            var w = new PayloadWriter();
            w.Byte(KIND_CLICK);
            w.Byte((byte)SelectedCrewIndex());
            w.Byte(hasHit ? (byte)1 : (byte)0);
            w.Float(local.x);
            w.Float(local.y);
            w.Float(local.z);
            w.Str(ItemPath.Of(item.transform));

            ClickCapture.Payload = w.ToArray();
            ClickCapture.Active = true;
        }

        /// <summary>Send the candidate click only if the handler produced no semantic command.</summary>
        public static void EndClickCapture()
        {
            try
            {
                if (ClickCapture.Active && ClickCapture.SemanticSent == 0 && ClickCapture.Payload != null)
                {
                    CoopPlugin plugin = CoopPlugin.Local;
                    if (plugin != null && plugin.IsOnline)
                    {
                        plugin.SendCommand(ClickCapture.Payload);
                        Sent++;
                    }
                }
            }
            catch { }
            finally
            {
                ClickCapture.Active = false;
                ClickCapture.Payload = null;
            }
        }

        private static bool IsUnderStationPanel(Transform t)
        {
            Transform cur = t;
            while (cur != null)
            {
                if (cur.GetComponent<StationPanel>() != null) return true;
                cur = cur.parent;
            }
            return false;
        }

        private static FieldInfo _navDirButtonField, _navClearButtonField;
        private static bool _navFieldResolved;

        /// <summary>Is this item one of the navigator's two course-marker buttons?</summary>
        private static bool IsNavigatorMarker(tk2dUIItem item)
        {
            try
            {
                Transform cur = item.transform;
                while (cur != null)
                {
                    StationPanel panel = cur.GetComponent<StationPanel>();
                    if (panel != null)
                    {
                        if (!(panel is NavigatorStationPanel)) return false;

                        if (!_navFieldResolved)
                        {
                            _navFieldResolved = true;
                            _navDirButtonField = AccessTools.Field(typeof(NavigatorStationPanel), "m_directionMarkerButton");
                            _navClearButtonField = AccessTools.Field(typeof(NavigatorStationPanel), "m_clearMarkerButton");
                        }

                        object dirBtn = _navDirButtonField != null ? _navDirButtonField.GetValue(panel) : null;
                        object clearBtn = _navClearButtonField != null ? _navClearButtonField.GetValue(panel) : null;
                        return ReferenceEquals(dirBtn, item) || ReferenceEquals(clearBtn, item);
                    }
                    cur = cur.parent;
                }
            }
            catch { }
            return false;
        }

        // ---------------------------------------------------------------
        // replay (peer's command arrived)
        // ---------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
            CoopPlugin.MarkStep("cmdApply kind=" + payload[0] + " len=" + payload.Length);

            PayloadReader r = new PayloadReader(payload);
            byte kind = r.Byte();
            if (kind != KIND_CLICK)
            {
                // Semantic station actions (KIND_ALTITUDE ... KIND_SPEED, KIND_NAV_*).
                // The kind byte is re-read by ActionSync as its discriminator.
                if (ActionSync.IsKind(kind))
                {
                    ActionSync.Apply(payload);
                }
                // Crew interactions (repair / extinguish / heal / pickup / winch / sit …).
                else if (kind == InteractionSync.KIND_INTERACT)
                {
                    InteractionSync.Apply(payload);
                }
                // Periodic host -> guest reconciliation (fuel / station locks / missiles).
                else if (PeriodicSync.IsKind(kind))
                {
                    PeriodicSync.Apply(payload);
                }
                // Combat / mission-objective sync (damage, health, tags, course).
                else if (CombatSync.IsKind(kind))
                {
                    CombatSync.Apply(payload);
                }
                // Aircraft integrity / bomb racks / turret stations.
                else if (UnitSync.IsKind(kind))
                {
                    UnitSync.Apply(payload);
                }
                // Support ability timers (cooldown / active buff / cancel).
                else if (AbilitySync.IsKind(kind))
                {
                    AbilitySync.Apply(payload);
                }
                // One-shot full-state sync (host F8 "force sync" button).
                else if (kind == ForceSync.KIND_FULL)
                {
                    ForceSync.Apply(payload);
                }
                // Airbase config edits (KIND_UPGRADE ... KIND_INTEL) and crew
                // management (KIND_CREW_HIRE ... KIND_CREW_EDIT, v1.1.0).
                else if (ConfigSync.IsKind(kind))
                {
                    ConfigSync.Apply(payload);
                }
                return;
            }

            byte crewIdx = r.Byte();
            bool hasHit = r.Byte() != 0;
            float lx = r.Float();
            float ly = r.Float();
            float lz = r.Float();
            string path = r.Str();

            Transform tr = ItemPath.Resolve(path);
            if (tr == null)
            {
                Failed++;
                if (Failed <= 5) CoopPlugin.Log.LogWarning("Remote target not found: " + path);
                return;
            }

            tk2dUIItem item = tr.GetComponent<tk2dUIItem>();
            if (item == null) item = ClickRouter.FindUIItemInParents(tr);
            if (item == null)
            {
                Failed++;
                if (Failed <= 5) CoopPlugin.Log.LogWarning("Remote target has no tk2dUIItem: " + path);
                return;
            }

            GameObject bomber = Bomber();
            Vector3 world = (hasHit && bomber != null)
                ? bomber.transform.TransformPoint(new Vector3(lx, ly, lz))
                : item.transform.position;

            Camera cam = GameplayCamera();
            if (cam == null) return;
            Vector2 screenPos = cam.WorldToScreenPoint(world);

            CrewmanAvatar selected = null;
            if (crewIdx != 255)
            {
                try
                {
                    var spawner = Singleton<CrewSpawner>.Instance;
                    if (spawner != null) selected = spawner.Find(crewIdx);
                }
                catch { }
            }

            Applying = true;
            ActionSync.Applying = true;          // no echo: never re-capture the replay
            ActionSync.ReplayingClick = true;    // geometry-dependent handlers must skip
            try
            {
                ClickRouter.Dispatch(item, screenPos, selected);

                // SimulateDown leaves the item flagged as pressed; clear it so the
                // UI manager does not treat it as a second, real click later on.
                try
                {
                    if (_pressedField == null) _pressedField = AccessTools.Field(typeof(tk2dUIItem), "isPressed");
                    if (_pressedField != null) _pressedField.SetValue(item, false);
                }
                catch { }

                Applied++;
                if (Applied <= 10) CoopPlugin.Log.LogInfo("Remote click applied: " + path);
            }
            catch (Exception e)
            {
                Failed++;
                CoopPlugin.Log.LogWarning("Remote dispatch failed: " + e.Message);
            }
            finally
            {
                ActionSync.ReplayingClick = false;
                ActionSync.Applying = false;
                Applying = false;
            }
        }
    }

    /// <summary>
    /// A real mouse release on a UI item is the moment the game executes a click.
    /// Capture it there so we replicate exactly what the player did.
    /// </summary>
    [HarmonyPatch(typeof(tk2dUIItem), "Release")]
    internal static class tk2dUIItem_Release_Capture
    {
        static void Prefix(tk2dUIItem __instance)
        {
            try
            {
                if (!__instance.IsPressed) return;   // parent cascade / hover-out
                CommandSync.BeginClickCapture(__instance);
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("Click capture failed: " + e.Message);
            }
        }

        static void Postfix()
        {
            try { CommandSync.EndClickCapture(); } catch { }
        }
    }
}
