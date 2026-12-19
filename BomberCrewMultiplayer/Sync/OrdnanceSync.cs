using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BomberCrewCommon;
using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// v1.1.6: replayed ordnance on the peer keeps its visuals/audio/crater but must
    /// not deal damage a second time.
    ///
    /// A bomb drop (KIND_DROP_BOMBS) and a missile launch (KIND_GUNNER_MISSILE) are
    /// replayed on every peer so both screens show the bombs leaving the bay / the
    /// missile flying. Those replayed bombs/missiles were REAL objects: their
    /// explosions ran DamageUtils on the peer too, so one drop / one missile counted
    /// TWICE (host's copy + guest's copy, both reported through KIND_DAMAGE and
    /// applied everywhere).
    ///
    /// Fix: right before a remote drop is replayed, the bombs of the racks that are
    /// armed at that moment (after the same VerifyState ordering swap the game does)
    /// are marked remote. A remote rocket is marked when its TriggerEffect runs inside
    /// our ReplayMissile call. The single damage blob of a remote bomb
    /// (ExternalDamageExplicit.DoDamage(float)) / remote rocket (DoDamage()) is then
    /// skipped, so the explosion still shows but only the sender's damage is reported
    /// — targets, fighters and the bomber itself are each hit exactly once.
    ///
    /// Fail-safe: if any reflection lookup fails, nothing is marked and the old
    /// "both sides count" behaviour remains (never worse, never silent damage loss
    /// for locally fired ordnance — local bombs/rockets are never marked).
    /// </summary>
    internal static class OrdnanceSync
    {
        private static readonly HashSet<int> _remoteBombIds = new HashSet<int>();
        private static readonly HashSet<int> _remoteRocketIds = new HashSet<int>();
        private static bool _remoteRocketPending;
        private static bool _resolved;
        private static FieldInfo _fBombs;          // BombLoad.m_bombs : List<Bomb>[]
        private static FieldInfo _fBombRacks;      // BombLoad.m_bombRacks : BombRack[]
        private static FieldInfo _fUseOrdering;    // BombRack.m_useOrderingImportant
        private static FieldInfo _fReliesOn;       // BombRack.m_reliesOnIndex

        public static int MarkedBombs;
        public static int SuppressedBombs;
        public static int SuppressedRockets;

        /// <summary>v1.3.3: frame on which a LOCAL player bomb/rocket blast is
        /// running. UnitSync uses it on the guest to decide whether a hull hit is
        /// the guest's own ordnance (which only exists on the sender — upload it)
        /// or an enemy/duplicate hit (host-authoritative — never upload it).</summary>
        public static int LocalBlastFrame = -1;

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try { _fBombs = AccessTools.Field(typeof(BombLoad), "m_bombs"); } catch { }
            try { _fBombRacks = AccessTools.Field(typeof(BombLoad), "m_bombRacks"); } catch { }
            try
            {
                Type rackType = typeof(BombLoad).GetNestedType("BombRack",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (rackType != null)
                {
                    _fUseOrdering = AccessTools.Field(rackType, "m_useOrderingImportant");
                    _fReliesOn = AccessTools.Field(rackType, "m_reliesOnIndex");
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // marking (called when a REMOTE drop / launch is replayed)
        // ------------------------------------------------------------------

        /// <summary>
        /// Mark the bombs this remote drop is about to release. Called right before
        /// load.DropBombs() on the peer; the rack states were written from the
        /// sender's snapshot just before, so this mirrors BombReleaseSequence's
        /// VerifyState() + "cached armed racks".
        /// </summary>
        public static void MarkRemoteDrop(BombLoad load)
        {
            try
            {
                if (load == null) return;
                Resolve();
                if (_fBombs == null || _fBombRacks == null || _fUseOrdering == null || _fReliesOn == null)
                    return;   // unknown layout: fail-safe (old behaviour)

                List<BombLoad.BombRackState> states = null;
                try { states = load.GetBombRackStates(); } catch { }
                if (states == null || states.Count == 0) return;

                int n = states.Count;
                bool[] armed = new bool[n];
                for (int i = 0; i < n; i++)
                    armed[i] = states[i] == BombLoad.BombRackState.Armed;

                // Mirror VerifyState(): ordering-dependent racks move their arm
                // flag to the rack they depend on.
                IList racks = null;
                try { racks = _fBombRacks.GetValue(load) as IList; } catch { }
                if (racks == null) return;
                int rackCount = Mathf.Min(n, racks.Count);
                for (int i = 0; i < rackCount; i++)
                {
                    object rack = racks[i];
                    if (rack == null) continue;
                    bool useOrdering = false;
                    int orderIdx = -1;
                    try { useOrdering = (bool)_fUseOrdering.GetValue(rack); } catch { }
                    try { orderIdx = (int)_fReliesOn.GetValue(rack); } catch { }
                    if (useOrdering && orderIdx >= 0 && orderIdx < n && armed[i] && !armed[orderIdx])
                    {
                        armed[i] = false;
                        armed[orderIdx] = true;
                    }
                }

                IList bombLists = null;
                try { bombLists = _fBombs.GetValue(load) as IList; } catch { }
                if (bombLists == null) return;

                int marked = 0;
                int lim = Mathf.Min(n, bombLists.Count);
                for (int i = 0; i < lim; i++)
                {
                    if (!armed[i]) continue;
                    IList list = bombLists[i] as IList;
                    if (list == null) continue;
                    for (int k = 0; k < list.Count; k++)
                    {
                        Bomb b = list[k] as Bomb;
                        if (b == null) continue;
                        if (_remoteBombIds.Add(b.GetInstanceID())) marked++;
                    }
                }
                MarkedBombs += marked;
                if (_remoteBombIds.Count > 512) _remoteBombIds.Clear();   // safety cap
            }
            catch { }
        }

        public static void BeginRemoteRocket() { _remoteRocketPending = true; }

        public static void EndRemoteRocket() { _remoteRocketPending = false; }

        /// <summary>Postfix of ProjectileEffectRocketHomingPlayer.TriggerEffect:
        /// runs synchronously inside BomberMissileLauncher.FireMissile during our
        /// replay, so a pending marker identifies this exact projectile.</summary>
        public static void OnRocketSpawned(ProjectileEffectRocketHomingPlayer rocket)
        {
            if (!_remoteRocketPending || rocket == null) return;
            _remoteRocketPending = false;
            try
            {
                _remoteRocketIds.Add(rocket.gameObject.GetInstanceID());
                if (_remoteRocketIds.Count > 128) _remoteRocketIds.Clear();
            }
            catch { }
        }

        /// <summary>Clear markings when the bomber changes / mission ends (ids can be
        /// reused by new objects in the next mission).</summary>
        public static void Clear()
        {
            _remoteBombIds.Clear();
            _remoteRocketIds.Clear();
            _remoteRocketPending = false;
            LocalBlastFrame = -1;
        }

        // ------------------------------------------------------------------
        // suppression (prefix of ExternalDamageExplicit.DoDamage overloads)
        // ------------------------------------------------------------------

        /// <summary>True when this damage blob belongs to a remote-replayed bomb;
        /// consumes the mark so a later local explosion with the same id is not
        /// suppressed.</summary>
        public static bool SuppressIfRemoteBomb(ExternalDamageExplicit ed)
        {
            try
            {
                if (ed == null) return false;
                Bomb b = ed.GetComponentInParent<Bomb>();
                if (b == null) return false;
                if (_remoteBombIds.Count > 0 && _remoteBombIds.Remove(b.GetInstanceID()))
                {
                    SuppressedBombs++;
                    return true;
                }
                // v1.3.3: a non-marked Bomb blast is a LOCAL player bomb — mark the
                // frame so the guest uploads the hull damage it causes.
                LocalBlastFrame = Time.frameCount;
                return false;
            }
            catch { return false; }
        }

        /// <summary>Same for the no-arg overload used by player rockets.</summary>
        public static bool SuppressIfRemoteRocket(ExternalDamageExplicit ed)
        {
            try
            {
                if (ed == null) return false;
                ProjectileEffectRocketHomingPlayer r = ed.GetComponentInParent<ProjectileEffectRocketHomingPlayer>();
                if (r == null) return false;
                if (_remoteRocketIds.Count > 0 && _remoteRocketIds.Remove(r.gameObject.GetInstanceID()))
                {
                    SuppressedRockets++;
                    return true;
                }
                // v1.3.3: a non-marked player rocket is a LOCAL launch — its blast
                // counts on the sender (and the guest uploads hull damage from it).
                LocalBlastFrame = Time.frameCount;
                return false;
            }
            catch { return false; }
        }
    }

    // --- v1.1.6 patches ---------------------------------------------------

    [HarmonyPatch(typeof(ProjectileEffectRocketHomingPlayer), "TriggerEffect")]
    internal static class P_Rocket_TriggerEffect
    {
        static void Postfix(ProjectileEffectRocketHomingPlayer __instance)
        {
            try { OrdnanceSync.OnRocketSpawned(__instance); } catch { }
        }
    }

    [HarmonyPatch(typeof(ExternalDamageExplicit), "DoDamage", new Type[] { typeof(float) })]
    internal static class P_ExternalDamage_DoDamageFloat
    {
        static bool Prefix(ExternalDamageExplicit __instance)
        {
            try { return !OrdnanceSync.SuppressIfRemoteBomb(__instance); } catch { return true; }
        }
    }

    [HarmonyPatch(typeof(ExternalDamageExplicit), "DoDamage", new Type[0])]
    internal static class P_ExternalDamage_DoDamageNoArg
    {
        static bool Prefix(ExternalDamageExplicit __instance)
        {
            try { return !OrdnanceSync.SuppressIfRemoteRocket(__instance); } catch { return true; }
        }
    }
}
