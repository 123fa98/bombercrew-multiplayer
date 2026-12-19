using System;
using System.Collections.Generic;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// Airbase (hangar) config sync (v0.5). Both players may edit the aircraft and
    /// crew loadout; changes are replayed semantically on the peer so both save files
    /// stay identical.
    ///
    /// These three methods are the single choke points for every loadout edit:
    ///   * BomberUpgradeConfig.SetUpgrade          -> aircraft equipment slots
    ///   * BomberUpgradeConfig.SetUpgradeDetail    -> rack contents / livery text
    ///   * Crewman.SetEquippedFor                  -> crew gear (headgear/oxygen/vest…)
    ///
    /// Kinds ride on the shared MSG_CMD routing byte (see CommandSync.Apply).
    /// </summary>
    internal static class ConfigSync
    {
        public const byte KIND_UPGRADE = 15;         // payload: str slotId, str typeName (""=remove)
        public const byte KIND_UPGRADE_DETAIL = 16;  // payload: str slotId, str detail, str value
        public const byte KIND_CREW_EQUIP = 17;      // payload: int crewIndex, byte gearType, str equipName
        public const byte KIND_BALANCE = 18;         // payload: int delta (AddBalance)
        public const byte KIND_INTEL = 19;           // payload: int delta (AddIntel)
        // v1.1.0: airbase crew management
        public const byte KIND_CREW_HIRE = 50;       // payload: str crewmanJson (full Crewman)
        public const byte KIND_CREW_TRAIN = 51;      // payload: int crewIndex, byte skill (0..7, 255=remove secondary)
        public const byte KIND_CREW_EDIT = 52;       // payload: int crewIndex, byte field, int intValue, str strValue
        // v1.1.1: bomber name (BomberUpgradeScreenController rename)
        public const byte KIND_BOMBER_NAME = 53;     // payload: str name
        // v1.3.12: bomb-bay load config (host authoritative). payload: str configName
        public const byte KIND_BOMB_LOAD = 54;

        /// <summary>True while a remote config edit is being applied (suppresses re-capture).</summary>
        public static bool Applying;

        public static int Sent;
        public static int Applied;
        public static int Failed;
        public static int CrewSent;
        public static int CrewApplied;
        public static int CrewFailed;
        public static int CrewDeferred;
        public static int BombLoadSent;
        public static int BombLoadApplied;

        public static bool IsKind(byte kind)
        {
            return (kind >= KIND_UPGRADE && kind <= KIND_INTEL)
                || (kind >= KIND_CREW_HIRE && kind <= KIND_CREW_EDIT)
                || kind == KIND_BOMBER_NAME
                || kind == KIND_BOMB_LOAD;
        }

        private static bool IsCrewKind(byte kind)
        {
            return kind >= KIND_CREW_HIRE && kind <= KIND_CREW_EDIT;
        }

        // v1.1.0: crew-management commands that arrive while the peer is not yet
        // in the (stable) airbase — e.g. the host hires a crewman the moment the
        // airbase load finishes while the guest is still loading it — are queued
        // here and applied once the airbase + save are ready, instead of being
        // dropped or applied to the wrong save.
        private class Deferred
        {
            public byte[] Payload;
            public float Since;
        }

        private static readonly List<Deferred> _deferredCrew = new List<Deferred>();
        private const float CrewDeferSeconds = 30f;

        private static bool CrewReady()
        {
            try
            {
                if (!SessionSync.IsInAirbaseScene() || SessionSync.IsLoading()) return false;
                if (Singleton<CrewContainer>.Instance == null) return false;
                if (Singleton<SaveDataContainer>.Instance == null) return false;
                return Singleton<SaveDataContainer>.Instance.Get() != null;
            }
            catch { return false; }
        }

        /// <summary>Called once per frame (ActionSync.ReplayPending) to drain deferred crew ops.</summary>
        public static void Tick()
        {
            if (_deferredCrew.Count == 0) return;
            try
            {
                if (!CrewReady()) return;
                float now = UnityEngine.Time.unscaledTime;
                for (int i = 0; i < _deferredCrew.Count; i++)
                {
                    Deferred d = _deferredCrew[i];
                    if (now - d.Since > CrewDeferSeconds)
                    {
                        _deferredCrew.RemoveAt(i);
                        i--;
                        CrewFailed++;
                        if (CrewFailed <= 10) CoopPlugin.Log.LogWarning("Deferred crew op expired (peer never became ready).");
                        continue;
                    }
                    _deferredCrew.RemoveAt(i);
                    i--;
                    CrewDeferred--;
                    Apply(d.Payload);
                }
            }
            catch { }
        }

        // ---------------------------------------------------------------
        // send helpers
        // ---------------------------------------------------------------

        public static int DeferredCount { get { return _deferredCrew.Count; } }

        private static void SendRaw(byte kind, byte[] tail)
        {
            if (Applying) return;
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsOnline) return;

            byte[] payload = new byte[1 + tail.Length];
            payload[0] = kind;
            Buffer.BlockCopy(tail, 0, payload, 1, tail.Length);
            plugin.SendCommand(payload);
            Sent++;
        }

        public static void CaptureUpgrade(string slotId, string typeName)
        {
            if (Applying) return;
            if (!AirbaseReady()) return;   // v1.1.1: ignore init/new-game/menu edits
            var w = new PayloadWriter();
            w.Str(slotId);
            w.Str(typeName ?? "");
            SendRaw(KIND_UPGRADE, w.ToArray());
        }

        public static void CaptureUpgradeDetail(string slotId, string detail, string value)
        {
            if (Applying) return;
            if (!AirbaseReady()) return;   // v1.1.1
            var w = new PayloadWriter();
            w.Str(slotId);
            w.Str(detail);
            w.Str(value ?? "");
            SendRaw(KIND_UPGRADE_DETAIL, w.ToArray());
        }

        public static void CaptureCrewEquip(int crewIndex, byte gearType, string equipName)
        {
            if (Applying) return;
            if (!AirbaseReady()) return;   // v1.1.1
            var w = new PayloadWriter();
            w.Int(crewIndex);
            w.Byte(gearType);
            w.Str(equipName ?? "");
            SendRaw(KIND_CREW_EQUIP, w.ToArray());
        }

        public static void CaptureBalance(int delta)
        {
            if (Applying || delta == 0) return;
            if (!AirbaseReady()) return;   // v1.1.1
            var w = new PayloadWriter();
            w.Int(delta);
            SendRaw(KIND_BALANCE, w.ToArray());
        }

        public static void CaptureIntel(int delta)
        {
            if (Applying || delta == 0) return;
            if (!AirbaseReady()) return;   // v1.1.1
            var w = new PayloadWriter();
            w.Int(delta);
            SendRaw(KIND_INTEL, w.ToArray());
        }

        /// <summary>Bomber name (rename in the upgrade screen).</summary>
        /// <summary>v1.3.12: host changed the bomb-bay load config (endless wave
        /// loadouts / mission scripts call BombBay.SetBombLoadType). Broadcast the
        /// config's asset name; the guest looks the same ScriptableObject up by name
        /// and re-applies it.</summary>
        public static void CaptureBombLoad(BombLoadConfig config)
        {
            if (Applying || ActionSync.Applying || config == null) return;
            // v1.3.13: SetBombLoadType calls Reset() even when the config is unchanged
            // (the host re-arms its own bomb load) - only a real config change needs
            // to be broadcast (the guest must not be reset for a no-op).
            if (config == CurrentBombLoadConfig()) return;
            string name = "";
            try { name = config.name; } catch { }
            if (string.IsNullOrEmpty(name)) return;
            var w = new PayloadWriter();
            w.Str(name);
            SendRaw(KIND_BOMB_LOAD, w.ToArray());
            BombLoadSent++;
        }

        public static BombLoadConfig CurrentBombLoadConfig()
        {
            try { return Singleton<GameFlow>.Instance.GetCurrentMissionInfo().GetCurrentlySelectedMissionDetails().m_bombLoadConfig; }
            catch { return null; }
        }

        public static BombLoadConfig FindBombLoadConfig(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                BombLoadConfig[] all = Resources.FindObjectsOfTypeAll<BombLoadConfig>();
                if (all != null)
                    for (int i = 0; i < all.Length; i++)
                        if (all[i] != null && all[i].name == name) return all[i];
            }
            catch { }
            return null;
        }

        public static void CaptureBomberName(string name)
        {
            if (Applying) return;
            if (!AirbaseReady()) return;
            if (name == null) return;
            var w = new PayloadWriter();
            w.Str(name);
            SendRaw(KIND_BOMBER_NAME, w.ToArray());
        }

        // ---------------------------------------------------------------
        // v1.1.0: airbase crew management capture
        // ---------------------------------------------------------------

        private static bool AirbaseReady()
        {
            try
            {
                // v1.2.1: a programmatic follow is not player input. E.g. the guest's
                // endless-airbase follow runs EndlessModeGameFlow.ResetEndlessMode ->
                // SetLoadout (SetUpgrade / AddBalance / SetEquippedFor / SetName); those
                // must not be captured as guest edits and sent to the host.
                if (SessionHooks.Following) return false;
                CoopPlugin plugin = CoopPlugin.Local;
                if (plugin == null || !plugin.IsOnline) return false;
                if (!SessionSync.IsInAirbaseScene() || SessionSync.IsLoading()) return false;
                return Singleton<SaveDataContainer>.Instance != null
                    && Singleton<SaveDataContainer>.Instance.Get() != null;
            }
            catch { return false; }
        }

        private static int CrewIndexOf(Crewman cm)
        {
            try
            {
                var list = Singleton<SaveDataContainer>.Instance.Get().GetActiveCrewmen();
                for (int i = 0; i < list.Count; i++)
                    if (list[i] == cm) return i;
            }
            catch { }
            return -1;
        }

        /// <summary>Recruit: the whole Crewman travels as JSON (names / skills / trait /
        /// appearance / equipped items).</summary>
        public static void CaptureCrewHire(Crewman crewman)
        {
            if (Applying || crewman == null) return;
            if (!AirbaseReady()) return;
            string json = null;
            try { json = JsonConvert.SerializeObject(crewman); } catch { return; }
            if (string.IsNullOrEmpty(json)) return;
            var w = new PayloadWriter();
            w.Str(json);
            Chase(KIND_CREW_HIRE, w.ToArray());
        }

        /// <summary>Training: secondary skill train (0..7) or retrain/remove (255).</summary>
        public static void CaptureCrewTrain(Crewman cm, int skillOrRemove)
        {
            if (Applying || cm == null) return;
            if (!AirbaseReady()) return;
            int idx = CrewIndexOf(cm);
            if (idx < 0) return;
            var w = new PayloadWriter();
            w.Int(idx);
            w.Byte((byte)Mathf.Clamp(skillOrRemove, 0, 255));
            Chase(KIND_CREW_TRAIN, w.ToArray());
        }

        public const byte EDIT_FIRST_NAME = 1;
        public const byte EDIT_SURNAME = 2;
        public const byte EDIT_HAIR_VARIATION = 3;
        public const byte EDIT_HAIR_COLOR = 4;
        public const byte EDIT_SKIN_TONE = 5;
        public const byte EDIT_MOUTH = 6;
        public const byte EDIT_EYES = 7;
        public const byte EDIT_FACIAL_HAIR = 8;
        public const byte EDIT_BODY_TYPE = 9;

        /// <summary>Rename / appearance edit (PopupEditCharacter setters).</summary>
        public static void CaptureCrewEdit(Crewman cm, byte field, int intValue, string strValue)
        {
            if (Applying || cm == null) return;
            if (!AirbaseReady()) return;
            int idx = CrewIndexOf(cm);
            if (idx < 0) return;
            var w = new PayloadWriter();
            w.Int(idx);
            w.Byte(field);
            w.Int(intValue);
            w.Str(strValue ?? "");
            Chase(KIND_CREW_EDIT, w.ToArray());
        }

        private static void Chase(byte kind, byte[] tail)
        {
            if (Applying) return;
            CoopPlugin plugin = CoopPlugin.Local;
            if (plugin == null || !plugin.IsOnline) return;
            byte[] payload = new byte[1 + tail.Length];
            payload[0] = kind;
            Buffer.BlockCopy(tail, 0, payload, 1, tail.Length);
            plugin.SendCommand(payload);
            Sent++;
            CrewSent++;
        }

        // ---------------------------------------------------------------
        // replay
        // ---------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 1) return;
            byte kind = payload[0];

            // v1.1.0: crew-management ops must land on the host's save, in the
            // airbase. If this peer is not ready yet, park the packet for a while.
            if (IsCrewKind(kind) && !CrewReady())
            {
                _deferredCrew.Add(new Deferred { Payload = payload, Since = Time.unscaledTime });
                CrewDeferred++;
                return;
            }

            byte[] body = new byte[payload.Length - 1];
            Buffer.BlockCopy(payload, 1, body, 0, body.Length);
            PayloadReader r = new PayloadReader(body);

            Applying = true;
            try
            {
                switch (kind)
                {
                    case KIND_UPGRADE:
                        {
                            string slotId = r.Str();
                            string typeName = r.Str();
                            var config = Singleton<BomberContainer>.Instance.GetCurrentConfig();
                            EquipmentUpgradeFittableBase eq = string.IsNullOrEmpty(typeName)
                                ? null
                                : Singleton<BomberUpgradeCatalogueLoader>.Instance.GetCatalogue().GetByName(typeName);
                            config.SetUpgrade(slotId, eq);
                            break;
                        }
                    case KIND_UPGRADE_DETAIL:
                        {
                            string slotId = r.Str();
                            string detail = r.Str();
                            string value = r.Str();
                            var config = Singleton<BomberContainer>.Instance.GetCurrentConfig();
                            config.SetUpgradeDetail(slotId, detail, value);
                            break;
                        }
                    case KIND_CREW_EQUIP:
                        {
                            int crewIndex = r.Int();
                            byte gearType = r.Byte();
                            string equipName = r.Str();
                            Crewman cm = Singleton<CrewContainer>.Instance.GetCrewman(crewIndex);
                            if (cm != null)
                            {
                                CrewmanEquipmentBase eq = Singleton<CrewmanGearCatalogueLoader>.Instance.GetCatalogue().GetByName(equipName);
                                if (eq != null)
                                    cm.SetEquippedFor((CrewmanGearType)gearType, eq);
                            }
                            break;
                        }
                    case KIND_BALANCE:
                        {
                            int delta = r.Int();
                            Singleton<SaveDataContainer>.Instance.Get().AddBalance(delta);
                            break;
                        }
                    case KIND_INTEL:
                        {
                            int delta = r.Int();
                            Singleton<SaveDataContainer>.Instance.Get().AddIntel(delta);
                            break;
                        }
                    case KIND_CREW_HIRE:
                        {
                            string json = r.Str();
                            Crewman cm = null;
                            try { cm = JsonConvert.DeserializeObject<Crewman>(json); } catch { }
                            if (cm == null) { CrewFailed++; Failed++; return; }
                            var cc = Singleton<CrewContainer>.Instance;
                            if (cc == null) { CrewFailed++; Failed++; return; }
                            cc.HireNewCrewman(cm);
                            break;
                        }
                    case KIND_CREW_TRAIN:
                        {
                            int idx = r.Int();
                            byte skill = r.Byte();
                            Crewman cm = Singleton<CrewContainer>.Instance.GetCrewman(idx);
                            if (cm == null) { CrewFailed++; Failed++; return; }
                            if (skill == 255) cm.RemoveSecondarySkill();
                            else cm.TrainSecondarySkill((Crewman.SpecialisationSkill)skill);
                            break;
                        }
                    case KIND_CREW_EDIT:
                        {
                            int idx = r.Int();
                            byte field = r.Byte();
                            int ival = r.Int();
                            string sval = r.Str();
                            Crewman cm = Singleton<CrewContainer>.Instance.GetCrewman(idx);
                            if (cm == null) { CrewFailed++; Failed++; return; }
                            switch (field)
                            {
                                case EDIT_FIRST_NAME: cm.SetFirstName(sval ?? ""); break;
                                case EDIT_SURNAME: cm.SetSurname(sval ?? ""); break;
                                case EDIT_HAIR_VARIATION: cm.SetHairVariation(ival); break;
                                case EDIT_HAIR_COLOR: cm.SetHairColor(ival); break;
                                case EDIT_SKIN_TONE: cm.SetSkinTone(ival); break;
                                case EDIT_MOUTH: cm.SetMouthType(ival); break;
                                case EDIT_EYES: cm.SetEyes(ival); break;
                                case EDIT_FACIAL_HAIR: cm.SetFacialHairVariation(ival); break;
                                case EDIT_BODY_TYPE:
                                    if ((int)cm.GetModelType() != ival) cm.ChangeBodyType();
                                    break;
                                default: CrewFailed++; Failed++; return;
                            }
                            try { cm.RefreshPortrait(); } catch { }
                            break;
                        }
                    case KIND_BOMBER_NAME:
                        {
                            string name = r.Str();
                            var cfg = Singleton<BomberContainer>.Instance.GetCurrentConfig();
                            if (cfg != null && cfg.GetName() != name) cfg.SetName(name);
                            break;
                        }
                    case KIND_BOMB_LOAD:
                        {
                            string cfgName = r.Str();
                            BombLoadConfig cfg = FindBombLoadConfig(cfgName);
                            BombBay bay = null;
                            try { bay = Singleton<BomberSpawn>.Instance.GetBomberSystems().GetBombBay(); } catch { }
                            if (cfg == null || bay == null)
                            {
                                if (Failed++ < 10) CoopPlugin.Log.LogWarning("Remote bomb load config not found: " + cfgName);
                                return;
                            }
                            // v1.3.13: SetBombLoadType() always Reset()s the bomb load
                            // (destroys + re-instantiates it, re-loading every rack) -
                            // skip when the guest already has this config.
                            if (cfg == CurrentBombLoadConfig()) break;
                            bay.SetBombLoadType(cfg);
                            BombLoadApplied++;
                            break;
                        }
                    default:
                        Failed++;
                        return;
                }
                Applied++;
                if (IsCrewKind(kind)) CrewApplied++;
                if (kind == KIND_BOMBER_NAME) CrewApplied++;
            }
            catch (Exception e)
            {
                Failed++;
                if (IsCrewKind(kind)) CrewFailed++;
                if (Failed <= 10) CoopPlugin.Log.LogWarning("Remote config edit failed: " + e.Message);
            }
            finally
            {
                Applying = false;
            }
        }
    }

    // ------------------------------------------------------------------
    // Capture prefixes
    // ------------------------------------------------------------------

    [HarmonyPatch(typeof(BomberUpgradeConfig), "SetUpgrade")]
    internal static class P_BomberUpgrade_SetUpgrade
    {
        static void Prefix(string slotId, EquipmentUpgradeFittableBase fromType)
        {
            try { ConfigSync.CaptureUpgrade(slotId, fromType != null ? fromType.name : ""); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(BomberUpgradeConfig), "SetUpgradeDetail")]
    internal static class P_BomberUpgrade_SetUpgradeDetail
    {
        static void Prefix(string slotId, string detail, string value)
        {
            try { ConfigSync.CaptureUpgradeDetail(slotId, detail, value); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(BomberUpgradeConfig), "SetName")]
    internal static class P_BomberUpgrade_SetName
    {
        static void Prefix(string nameIn)
        {
            try { ConfigSync.CaptureBomberName(nameIn); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetEquippedFor")]
    internal static class P_Crewman_SetEquippedFor
    {
        static void Prefix(Crewman __instance, CrewmanGearType typeBase, CrewmanEquipmentBase equipment)
        {
            try
            {
                // Resolve the crewman's index in the active list for cross-instance identity.
                int idx = -1;
                try
                {
                    var list = Singleton<SaveDataContainer>.Instance.Get().GetActiveCrewmen();
                    for (int i = 0; i < list.Count; i++)
                        if (list[i] == __instance) { idx = i; break; }
                }
                catch { }
                if (idx < 0) return;

                ConfigSync.CaptureCrewEquip(idx, (byte)typeBase, equipment != null ? equipment.name : "");
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(SaveData), "AddBalance")]
    internal static class P_SaveData_AddBalance
    {
        static void Prefix(int amt)
        {
            try { ConfigSync.CaptureBalance(amt); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(SaveData), "AddIntel")]
    internal static class P_SaveData_AddIntel
    {
        static void Prefix(int amt)
        {
            try { ConfigSync.CaptureIntel(amt); }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // v1.1.0: airbase crew management (recruit / train / rename+appearance)
    // ------------------------------------------------------------------

    [HarmonyPatch(typeof(SaveData), "AddNewCrewman")]
    internal static class P_SaveData_AddNewCrewman
    {
        static void Prefix(Crewman crewman)
        {
            try { ConfigSync.CaptureCrewHire(crewman); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "TrainSecondarySkill")]
    internal static class P_Crewman_TrainSecondarySkill
    {
        static void Prefix(Crewman __instance, Crewman.SpecialisationSkill skill)
        {
            try { ConfigSync.CaptureCrewTrain(__instance, (int)skill); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "RemoveSecondarySkill")]
    internal static class P_Crewman_RemoveSecondarySkill
    {
        static void Prefix(Crewman __instance)
        {
            try { ConfigSync.CaptureCrewTrain(__instance, 255); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetFirstName")]
    internal static class P_Crewman_SetFirstName
    {
        static void Prefix(Crewman __instance, string newName)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_FIRST_NAME, 0, newName); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetSurname")]
    internal static class P_Crewman_SetSurname
    {
        static void Prefix(Crewman __instance, string newName)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_SURNAME, 0, newName); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetHairVariation")]
    internal static class P_Crewman_SetHairVariation
    {
        static void Prefix(Crewman __instance, int index)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_HAIR_VARIATION, index, ""); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetHairColor")]
    internal static class P_Crewman_SetHairColor
    {
        static void Prefix(Crewman __instance, int index)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_HAIR_COLOR, index, ""); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetSkinTone")]
    internal static class P_Crewman_SetSkinTone
    {
        static void Prefix(Crewman __instance, int index)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_SKIN_TONE, index, ""); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetMouthType")]
    internal static class P_Crewman_SetMouthType
    {
        static void Prefix(Crewman __instance, int index)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_MOUTH, index, ""); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetEyes")]
    internal static class P_Crewman_SetEyes
    {
        static void Prefix(Crewman __instance, int index)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_EYES, index, ""); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "SetFacialHairVariation")]
    internal static class P_Crewman_SetFacialHairVariation
    {
        static void Prefix(Crewman __instance, int val)
        {
            try { ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_FACIAL_HAIR, val, ""); } catch { }
        }
    }

    [HarmonyPatch(typeof(Crewman), "ChangeBodyType")]
    internal static class P_Crewman_ChangeBodyType
    {
        static void Postfix(Crewman __instance)
        {
            try
            {
                int type = 0;
                try { type = (int)__instance.GetModelType(); } catch { }
                ConfigSync.CaptureCrewEdit(__instance, ConfigSync.EDIT_BODY_TYPE, type, "");
            }
            catch { }
        }
    }

    /// <summary>
    /// v1.3.12: BombBay.SetBombLoadType(BombLoadConfig) — the bomb-bay loadout
    /// (standard / three-target / grand slam ...) is chosen by mission scripts
    /// (endless waves switch it every wave; campaign triggers may too).
    /// Host: capture + broadcast the config asset name.
    /// Guest: the local script's choice is ignored (host authoritative) — the
    /// host's KIND_BOMB_LOAD applies it. Allowed while following the host's flow
    /// (mission setup) and fail-open when the host has been silent for >3 s.
    /// </summary>
    [HarmonyPatch(typeof(BombBay), "SetBombLoadType")]
    internal static class P_BombBay_SetBombLoadType
    {
        static bool Prefix(BombLoadConfig newConfig)
        {
            try
            {
                if (ConfigSync.Applying || ActionSync.Applying) return true;
                if (SessionHooks.Following) return true;
                CoopPlugin plugin = CoopPlugin.Local;
                if (plugin == null || !plugin.IsOnline) return true;
                if (plugin.IsHost)
                {
                    ConfigSync.CaptureBombLoad(newConfig);
                    return true;
                }
                return UnitSync.SinceHostPacket > 3f;
            }
            catch { return true; }
        }
    }
}
