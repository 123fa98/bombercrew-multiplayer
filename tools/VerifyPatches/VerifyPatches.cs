using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

// Verify that every Harmony patch target (class + method + parameter signature)
// actually exists in the game assembly. This catches the #1 runtime failure mode
// of the mod: a PatchAll() that throws because a target method was renamed/moved.
class VerifyPatches
{
    // class -> (method -> expected param type names)
    static readonly (string cls, string method, string[] prms)[] Targets = new[]
    {
        ("UISelector",            "GetScreenPosition",     new string[0]),
        ("BomberState",           "SetAltitudeTarget",     new[]{"System.Int32"}),
        ("LandingGear",           "Lower",                 new string[0]),
        ("LandingGear",           "Raise",                 new string[0]),
        ("BombBayDoors",          "Open",                  new string[0]),
        ("BombBayDoors",          "Close",                 new string[0]),
        ("StationFlightEngineer", "SetFuelMixRich",        new string[0]),
        ("StationFlightEngineer", "SetFuelMixCorrect",     new string[0]),
        ("BomberState",           "SetBailOutOrderActive", new[]{"System.Boolean"}),
        ("BomberState",           "TakeOff",               new string[0]),
        ("BombLoad",              "DropBombs",             new string[0]),
        ("BombLoad",              "ToggleArm",             new[]{"System.Int32"}),
        ("EngineExtinguisher",    "SetEnabled",            new[]{"System.Boolean"}),
        ("StationFlightEngineer", "DoRichBoost",           new string[0]),
        ("StationFlightEngineer", "DoLeanBoost",           new string[0]),
        ("BomberState",           "EmergencyLand",         new string[0]),
        ("BomberState",           "CancelEmergencyLand",   new string[0]),
        ("MissionCoordinator",    "SetAbort",              new[]{"System.Boolean"}),
        ("MissionSpeedControls",  "ToggleFFwd",            new string[0]),
        ("tk2dUIItem",            "Release",               new string[0]),
        ("SaveDataContainer",     "Load",                  new[]{"System.Int32"}),
        ("GameFlow",              "LoadGame",              new[]{"System.Int32"}),
        ("GameFlow",              "GoToMission",           new[]{"CampaignStructure/CampaignMission", "System.Boolean"}),
        ("GameFlow",              "StartNewGame",          new[]{"System.Int32"}),
        ("GameFlow",              "StartNewGameSkip",      new[]{"System.Int32"}),
        ("BomberUpgradeConfig",   "SetUpgrade",            new[]{"System.String","EquipmentUpgradeFittableBase"}),
        ("BomberUpgradeConfig",   "SetUpgradeDetail",      new[]{"System.String","System.String","System.String"}),
        ("Crewman",               "SetEquippedFor",        new[]{"CrewmanGearType","CrewmanEquipmentBase"}),
        ("SaveData",              "AddBalance",            new[]{"System.Int32"}),
        ("SaveData",              "AddIntel",              new[]{"System.Int32"}),
        ("GameFlow",              "GoToAirbaseBasic",      new string[0]),
        // v1.0.9: crew interactions / fuel transfer / station lock / keyboard speed
        ("ContextControl",        "DoInteraction",         new[]{"InteractiveItem/Interaction","InteractiveItem"}),
        ("Station",               "SetLockedInStation",    new[]{"System.Boolean"}),
        ("EngineerStationPanel",  "Update",                new string[0]),
        ("MissionSpeedControls",  "Update",                new string[0]),
        // v1.1.0: airbase crew management (hire / train / rename / appearance)
        ("SaveData",              "AddNewCrewman",         new[]{"Crewman"}),
        ("Crewman",               "TrainSecondarySkill",   new[]{"Crewman/SpecialisationSkill"}),
        ("Crewman",               "RemoveSecondarySkill",  new string[0]),
        ("Crewman",               "SetFirstName",          new[]{"System.String"}),
        ("Crewman",               "SetSurname",            new[]{"System.String"}),
        ("Crewman",               "SetHairVariation",      new[]{"System.Int32"}),
        ("Crewman",               "SetHairColor",          new[]{"System.Int32"}),
        ("Crewman",               "SetSkinTone",           new[]{"System.Int32"}),
        ("Crewman",               "SetMouthType",          new[]{"System.Int32"}),
        ("Crewman",               "SetEyes",               new[]{"System.Int32"}),
        ("Crewman",               "SetFacialHairVariation",new[]{"System.Int32"}),
        ("Crewman",               "ChangeBodyType",        new string[0]),
        // v1.1.1: bomber name
        ("BomberUpgradeConfig",   "SetName",               new[]{"System.String"}),
        // v1.1.3: host-driven mission end / debrief reload
        ("GameFlow",              "ToDebrief",             new string[0]),
        ("DebriefingScreen",      "OnExitClick",           new string[0]),
        // v1.1.4: quit-to-menu is host-only too
        ("GameFlow",              "ReturnToMainMenu",      new string[0]),
        // v1.1.5: endless-mode debrief reload
        ("EndlessDebriefingScreen","OnExitDebrief",        new string[0]),
        // v1.1.6: replayed bombs/rockets damage suppression
        ("ExternalDamageExplicit", "DoDamage",             new[]{"System.Single"}),
        ("ExternalDamageExplicit", "DoDamage",             new string[0]),
        ("ProjectileEffectRocketHomingPlayer", "TriggerEffect",
            new[]{"UnityEngine.Vector3","UnityEngine.Vector3","System.Single","System.Single",
                  "UnityEngine.LayerMask","UnityEngine.Vector3","System.Object","ProjectileType"}),
        // v1.3.2: fire-area (electrical fire) sync
        ("FireArea",              "Update",              new string[0]),
        ("FireArea",              "StartFire",           new[]{"System.Int32"}),
        // v1.3.11: mission boats (escort objectives) as targets
        ("BombBoat",              "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("FriendlyBoat",          "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        // v1.3.12: bomb-bay load config (host authoritative)
        ("BombBay",               "SetBombLoadType",       new[]{"BombLoadConfig"}),
        // v1.3.6 (audit completeness): dynamically installed patches
        //   UnitSync.InstallHullPatches -> 9 bomber-part types . DamageGetPassthrough
        ("BomberFuselageSection",     "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("Engine",                    "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("FuelTank",                  "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("FuelTankCombinationSystemDamage","DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("HydraulicsTank",            "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("OxygenTank",                "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("ElectricalSystem",          "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("LandingGearSingle",         "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        ("CrewmanAvatar",             "DamageGetPassthrough", new[]{"System.Single","DamageSource"}),
        //   AbilityPatches.Install -> SkillRefreshTimer.SkillTimer.Start / FinishEarly
        ("SkillRefreshTimer.SkillTimer","Start",           new[]{"System.Single","System.Single"}),
        ("SkillRefreshTimer.SkillTimer","FinishEarly",     new string[0]),
    };

    static int Main(string[] args)
    {
        string dll = args.Length > 0 ? args[0] : @"D:\2026-12-05-21-16-22\bombercrew-dualmouse\gamedlls\Assembly-CSharp.dll";
        var asm = AssemblyDefinition.ReadAssembly(dll);
        int fail = 0;

        // flat list including nested types (e.g. SkillRefreshTimer.SkillTimer)
        var allTypes = new List<TypeDefinition>();
        void Flatten(TypeDefinition t)
        {
            allTypes.Add(t);
            foreach (var n in t.NestedTypes) Flatten(n);
        }
        foreach (var t in asm.MainModule.Types) Flatten(t);

        foreach (var (cls, method, prms) in Targets)
        {
            var td = allTypes.FirstOrDefault(t => t.Name == cls
                || t.FullName.Replace('/', '.') == cls);
            if (td == null)
            {
                Console.WriteLine($"[MISSING TYPE] {cls}");
                fail++;
                continue;
            }

            // search including base types for inherited methods (e.g. tk2dUIItem.Release might be declared up-tree)
            var methods = td.Methods.Where(m => m.Name == method).ToList();
            if (methods.Count == 0)
            {
                Console.WriteLine($"[MISSING METHOD] {cls}.{method}");
                fail++;
                continue;
            }

            bool sigOk = false;
            foreach (var m in methods)
            {
                var names = m.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                if (names.SequenceEqual(prms))
                {
                    sigOk = true;
                    Console.WriteLine($"[OK] {cls}.{method}({string.Join(", ", names)})");
                    break;
                }
            }
            if (!sigOk)
            {
                Console.WriteLine($"[SIG MISMATCH] {cls}.{method} — found:");
                foreach (var m in methods)
                    Console.WriteLine($"    ({string.Join(", ", m.Parameters.Select(p => p.ParameterType.FullName))})");
                fail++;
            }
        }

        // ---- fields ----
        (string cls, string field)[] fields = new[]
        {
            ("ContextControl",       "m_currentlySelectedCrewman"),
            ("tk2dUIItem",           "isPressed"),
            ("MissionSpeedControls", "m_targetSpeed"),
            ("BomberState",          "m_currentFlightState"),
            // v1.0.9
            ("EngineerStationPanel", "m_transferLtoR"),
            ("EngineerStationPanel", "m_transferRtoL"),
            ("ContextControl",       "m_currentUIPanel"),
            ("Station",              "m_isLockedInStation"),
            ("MissionSpeedControls", "m_currentSpeed"),
            ("MissionSpeedControls", "m_isDoingSlowdown"),
            ("MissionSpeedControls", "m_slowdownAmountRemaining"),
            ("MissionSpeedControls", "m_maxSlowdownTime"),
            ("StationGunner",        "m_missileLauncher"),
            ("StationGunner",        "m_previousTarget"),
            ("MissionCoordinator",   "m_abortedMission"),
            // v1.1.1
            ("BomberMissileLauncher", "m_numMissiles"),
            ("BomberMissileLauncher", "m_currentMissileIndex"),
            ("BomberMissileLauncher", "m_missileHierarchies"),
            // v1.1.6
            ("BombLoad",              "m_bombs"),
            ("BombLoad",              "m_bombRacks"),
            // v1.2.2 endless variant sync
            ("EndlessModeGameFlow",   "m_allVariants"),
            ("EndlessModeGameFlow",   "m_defaultVariant"),
            // v1.3.11 mission boat start health (m_startingHealth)
            ("BombBoat",              "m_startingHealth"),
            ("FriendlyBoat",          "m_startingHealth"),
            // v1.3.8 endless-mode score sync (nested result class)
            ("EndlessModeResult",     "m_waveReached"),
            ("EndlessModeResult",     "m_wavesActuallyCompleted"),
            ("EndlessModeResult",     "m_totalScore"),
            // v1.3.4 (audit completeness pass): fields used since earlier versions
            ("BomberCamera",          "m_lastBomberXRotation"),
            ("BomberCamera",          "m_lastXRotationExternal"),
            ("BomberCamera",          "m_trackingCamera"),
            ("BomberCamera",          "m_xRotation"),
            ("BomberCamera",          "m_currentZoomLevel"),
            ("BomberCamera",          "m_zoomLevels"),
            ("BomberFlightPhysicsModel", "m_landingMesh"),
            ("ContextControl",        "m_inputLockedCounter"),
            ("FuelTank",              "m_fuelLevel"),
            ("FuelTank",              "m_isLeaking"),
            ("NavigatorStationPanel", "m_clearMarkerButton"),
            ("NavigatorStationPanel", "m_directionMarkerButton"),
            ("RaycastGunTurret",      "m_firing"),
            ("StationFlightEngineer", "m_numExtinguishesLeft"),
            ("StationGunner",         "m_raycastGuns"),
            ("StationGunner",         "m_rotationNodeX"),
            ("StationGunner",         "m_rotationNodeY"),
            // v1.3.4 system unreliable mirror (reliability timers are random)
            ("HydraulicsTank",        "m_isUnreliable"),
            ("HydraulicsTank",        "m_unreliableTimer"),
            ("OxygenTank",            "m_isUnreliable"),
            ("OxygenTank",            "m_unreliableTimer"),
            ("ElectricalSystem",      "m_isUnreliable"),
            ("ElectricalSystem",      "m_unreliableTimer"),
            // v1.3.2 fire-area (electrical fire) mirror
            ("FireOverview",          "m_allInteractiveFireAreas"),
            ("FireArea",              "m_fireIntensity"),
            ("FireArea",              "m_fireCentreNumber"),
            ("FireArea",              "m_effectScaler"),
            // v1.3.1 engine fire mirror (ignite replication)
            ("Engine",                "m_isOnFire"),
            ("Engine",                "m_fireAmount"),
            ("Engine",                "m_engineFireFX"),
            ("Engine",                "m_fireFXInstance"),
            ("Engine",                "m_engineMesh"),
            // v1.3.0 force-sync ammo restore (raw AmmoFeed fields)
            ("AmmoFeed",              "m_currentAmmo"),
            ("AmmoFeed",              "m_numBelts"),
            ("AmmoFeed",              "m_isInfinite"),
            // v1.2.7 tutorial FIRST_MISSION rebuild
            ("GameFlow",              "m_initialMission"),
            ("GameFlow",              "m_initialMissionBombLoadConfig"),
            // v1.2.3 GameMode (campaign / DLC pack) sync
            ("GameFlow",              "m_defaultGameMode"),
            ("StartScreen",           "m_gameModeStandard"),
            ("StartScreen",           "m_gameModeEndless"),
            ("EndlessModePackSelect", "m_defaultGameMode"),
            ("EndlessModePackSelect", "m_dlcToLookFor"),
            ("EndlessModePackSelect", "m_dlcToLookFor2"),
            ("CampaignModePackSelect","m_defaultGameMode"),
            ("CampaignModePackSelect","m_dlcToLookFor"),
            // v1.6.0 host-authoritative fighter roster (FighterSync)
            ("FighterCoordinator",    "m_fighterTypePrefabsTotal"),
            ("FighterAI",             "m_currentState"),
            ("FighterPlane",          "m_explodeEffect"),
            ("AceFighterInMission",   "m_defeatObjective"),
            ("AceFighterInMission",   "m_isDestroyed"),
        };

        foreach (var (fcls, ffield) in fields)
        {
            var td = allTypes.FirstOrDefault(t => t.Name == fcls
                || t.FullName.Replace('/', '.') == fcls);
            if (td == null)
            {
                Console.WriteLine($"[MISSING TYPE] {fcls}");
                fail++;
                continue;
            }
            var fd = td.Fields.FirstOrDefault(f => f.Name == ffield);
            if (fd == null)
            {
                Console.WriteLine($"[MISSING FIELD] {fcls}.{ffield}");
                fail++;
            }
            else
            {
                Console.WriteLine($"[OK] {fcls}.{ffield} : {fd.FieldType.FullName}");
            }
        }

        Console.WriteLine(fail == 0 ? "ALL PATCH TARGETS VERIFIED" : $"{fail} TARGET(S) FAILED");
        return fail == 0 ? 0 : 1;
    }
}
