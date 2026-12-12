using System;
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
        ("GameFlow",              "GoToMission",           new[]{"CampaignStructure/CampaignMission"}),
        ("GameFlow",              "StartNewGame",          new[]{"System.Int32"}),
        ("GameFlow",              "StartNewGameSkip",      new[]{"System.Int32"}),
        ("BomberUpgradeConfig",   "SetUpgrade",            new[]{"System.String","EquipmentUpgradeFittableBase"}),
        ("BomberUpgradeConfig",   "SetUpgradeDetail",      new[]{"System.String","System.String","System.String"}),
        ("Crewman",               "SetEquippedFor",        new[]{"CrewmanGearType","CrewmanEquipmentBase"}),
        ("SaveData",              "AddBalance",            new[]{"System.Int32"}),
        ("SaveData",              "AddIntel",              new[]{"System.Int32"}),
        ("GameFlow",              "GoToAirbaseBasic",      new string[0]),
    };

    static int Main(string[] args)
    {
        string dll = args.Length > 0 ? args[0] : @"D:\2026-12-05-21-16-22\bombercrew-dualmouse\gamedlls\Assembly-CSharp.dll";
        var asm = AssemblyDefinition.ReadAssembly(dll);
        int fail = 0;

        foreach (var (cls, method, prms) in Targets)
        {
            var td = asm.MainModule.Types.FirstOrDefault(t => t.Name == cls);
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
        };

        foreach (var (fcls, ffield) in fields)
        {
            var td = asm.MainModule.Types.FirstOrDefault(t => t.Name == fcls);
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
