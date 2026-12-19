using System;
using System.Collections.Generic;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// v1.0.9: crew interaction channel (KIND_INTERACT = 35).
    ///
    /// Every crew interaction — repair, extinguish, heal, pick up / store an item,
    /// load an ammo belt, manual winch, bail out, sit at a station, medical bed —
    /// goes through ONE game entry point: ContextControl.DoInteraction(...).
    /// The old path forwarded the raw click (KIND_CLICK); the peer then resolved the
    /// teardrop marker, but the peer's UIInteractionMarker.m_crewman does not match
    /// the sender's selected crewman, so GetInteraction() returned null and no
    /// interaction ever started (the "乘员交互不同步" gap from ACTION-AUDIT.md).
    ///
    /// We now capture the semantic call (crewman index + interactive item path +
    /// interaction description) and replay it by queueing the same action on the
    /// peer's crewman (CrewmanAvatar.QueueAction), bypassing the UI entirely.
    /// If the peer's item/crewman state has not caught up yet (damage/hull state is
    /// authority-synced, so a repair order can arrive a few ms before the item is
    /// "damaged" there), the replay is retried for a few seconds instead of dropped.
    /// </summary>
    internal static class InteractionSync
    {
        public const byte KIND_INTERACT = 35;

        public static int Sent;
        public static int Applied;
        public static int Failed;
        public static int Retried;

        private class Pending
        {
            public byte[] Body;
            public float Since;
            public int Crew;
            public string Path;
            public string Desc;
            public int Tries;
        }

        private static readonly List<Pending> _pending = new List<Pending>();
        private const float RetrySeconds = 8f;
        private const int MaxPending = 64;

        public static int PendingCount { get { return _pending.Count; } }

        // ------------------------------------------------------------------
        // capture (local player ordered an interaction)
        // ------------------------------------------------------------------

        public static void Capture(CrewmanAvatar crewman, InteractiveItem item, InteractiveItem.Interaction interaction)
        {
            try
            {
                if (ActionSync.Applying) return;
                CoopPlugin plugin = CoopPlugin.Local;
                if (plugin == null || !plugin.IsOnline) return;
                if (SessionSync.IsLoading()) return;
                if (crewman == null || item == null || interaction == null) return;
                if (CommandSync.Bomber() == null) return;

                int crewIdx = 255;
                try { crewIdx = crewman.GetIndex(); } catch { }
                if (crewIdx < 0 || crewIdx > 254) return;

                string path = ItemPath.Of(item.transform);
                if (string.IsNullOrEmpty(path)) return;

                var w = new PayloadWriter();
                w.Byte((byte)crewIdx);
                w.Str(path);
                w.Str(interaction.m_description ?? "");
                Send(w.ToArray());
            }
            catch (Exception e)
            {
                if (Failed++ < 10) CoopPlugin.Log.LogWarning("Interact capture failed: " + e.Message);
            }
        }

        private static void Send(byte[] body)
        {
            if (ActionSync.Applying) return;
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsOnline) return;

            byte[] payload = new byte[1 + body.Length];
            payload[0] = KIND_INTERACT;
            Buffer.BlockCopy(body, 0, payload, 1, body.Length);
            plugin.SendCommand(payload);
            Sent++;

            // Supersede the click that raised it: the peer must not need the
            // teardrop marker UI to exist there.
            if (CommandSync.ClickCapture.Active) CommandSync.ClickCapture.SemanticSent++;
        }

        // ------------------------------------------------------------------
        // replay (peer's command arrived)
        // ------------------------------------------------------------------

        /// <summary>Called from CommandSync.Apply for KIND_INTERACT (payload[0] == kind).</summary>
        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;

            byte[] body = new byte[payload.Length - 1];
            Buffer.BlockCopy(payload, 1, body, 0, body.Length);

            Pending p = null;
            try { p = Parse(body); } catch { Failed++; return; }
            if (p == null) return;

            if (TryReplay(p))
            {
                Applied++;
                return;
            }

            p.Since = Time.unscaledTime;
            _pending.Add(p);
            if (_pending.Count > MaxPending) _pending.RemoveAt(0);
        }

        private static Pending Parse(byte[] body)
        {
            var r = new PayloadReader(body);
            var p = new Pending();
            p.Body = body;
            p.Crew = r.Byte();
            p.Path = r.Str();
            p.Desc = r.Str();
            return p;
        }

        /// <summary>Retry unresolved interactions. Called once per frame from CoopPlugin.Update.</summary>
        public static void Tick()
        {
            if (_pending.Count == 0) return;
            try
            {
                float now = Time.unscaledTime;
                for (int i = 0; i < _pending.Count; i++)
                {
                    Pending p = _pending[i];
                    if (TryReplay(p))
                    {
                        Applied++;
                        Retried++;
                        _pending.RemoveAt(i);
                        i--;
                        continue;
                    }
                    p.Tries++;
                    if (now - p.Since > RetrySeconds)
                    {
                        Failed++;
                        _pending.RemoveAt(i);
                        i--;
                        if (Failed <= 10)
                            CoopPlugin.Log.LogWarning("Remote interaction not resolved: crew=" + p.Crew
                                + " item=" + p.Path + " action=" + p.Desc + " tries=" + p.Tries);
                    }
                }
            }
            catch { }
        }

        /// <summary>Clear pending state when leaving the mission scene.</summary>
        public static void Reset()
        {
            _pending.Clear();
        }

        private static bool TryReplay(Pending p)
        {
            try
            {
                CrewSpawner spawner = Singleton<CrewSpawner>.Instance;
                if (spawner == null) return false;

                CrewmanAvatar ca = null;
                try { ca = spawner.Find(p.Crew); } catch { }
                if (ca == null) return false;

                Transform tr = ItemPath.Resolve(p.Path);
                if (tr == null) return false;

                InteractiveItem item = tr.GetComponent<InteractiveItem>();
                if (item == null) item = tr.GetComponentInParent<InteractiveItem>();
                if (item == null) return false;

                InteractiveItem.Interaction want = null;
                try { want = item.GetInteractionOptionsPublic(ca, true); } catch { }
                if (want == null) return false;

                string wantDesc = want.m_description ?? "";
                if (!string.IsNullOrEmpty(p.Desc) && wantDesc != p.Desc) return false;

                bool prev = ActionSync.Applying;
                ActionSync.Applying = true;
                try
                {
                    // Same call DoInteraction makes, minus the local UI/cursor/sfx
                    // side effects (the peer's own view/mouse must stay untouched).
                    ca.QueueAction(true, item, want);
                }
                finally
                {
                    ActionSync.Applying = prev;
                }
                return true;
            }
            catch (Exception e)
            {
                if (Failed++ < 10) CoopPlugin.Log.LogWarning("Interact replay error: " + e.Message);
                return true;    // do not retry a replay that threw; the state is broken
            }
        }
    }

    /// <summary>
    /// Capture the single interaction entry point. Every teardrop click, hotkey,
    /// ActionMenu option and auto/UI order calls DoInteraction(interaction, item)
    /// with the player's currently selected crewman.
    /// </summary>
    [HarmonyPatch(typeof(ContextControl), "DoInteraction")]
    internal static class P_DoInteraction
    {
        static void Prefix(ContextControl __instance, InteractiveItem.Interaction interaction, InteractiveItem item)
        {
            try
            {
                if (ActionSync.Applying) return;
                CrewmanAvatar selected = null;
                try { selected = __instance != null ? __instance.GetCurrentlySelected() : null; } catch { }
                InteractionSync.Capture(selected, item, interaction);
            }
            catch { }
        }
    }
}
