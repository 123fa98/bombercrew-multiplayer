using System;
using BomberCrewCommon;
using Coop.Net;
using HarmonyLib;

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

        /// <summary>True while a remote config edit is being applied (suppresses re-capture).</summary>
        public static bool Applying;

        public static int Sent;
        public static int Applied;
        public static int Failed;

        // ---------------------------------------------------------------
        // send helpers
        // ---------------------------------------------------------------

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
            var w = new PayloadWriter();
            w.Str(slotId);
            w.Str(typeName ?? "");
            SendRaw(KIND_UPGRADE, w.ToArray());
        }

        public static void CaptureUpgradeDetail(string slotId, string detail, string value)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Str(slotId);
            w.Str(detail);
            w.Str(value ?? "");
            SendRaw(KIND_UPGRADE_DETAIL, w.ToArray());
        }

        public static void CaptureCrewEquip(int crewIndex, byte gearType, string equipName)
        {
            if (Applying) return;
            var w = new PayloadWriter();
            w.Int(crewIndex);
            w.Byte(gearType);
            w.Str(equipName ?? "");
            SendRaw(KIND_CREW_EQUIP, w.ToArray());
        }

        public static void CaptureBalance(int delta)
        {
            if (Applying || delta == 0) return;
            var w = new PayloadWriter();
            w.Int(delta);
            SendRaw(KIND_BALANCE, w.ToArray());
        }

        public static void CaptureIntel(int delta)
        {
            if (Applying || delta == 0) return;
            var w = new PayloadWriter();
            w.Int(delta);
            SendRaw(KIND_INTEL, w.ToArray());
        }

        // ---------------------------------------------------------------
        // replay
        // ---------------------------------------------------------------

        public static void Apply(byte[] payload)
        {
            if (payload == null || payload.Length < 1) return;
            byte kind = payload[0];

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
                    default:
                        Failed++;
                        return;
                }
                Applied++;
            }
            catch (Exception e)
            {
                Failed++;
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
}
