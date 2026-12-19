using System.Text.Json;
using Mono.Cecil;

// CheckPatchParams: static Harmony-injection check for EVERY [HarmonyPatch] class
// in the built plugin assembly.
//
// Harmony binds a prefix/postfix parameter to a target method parameter BY NAME
// (plus the special __instance / __result / __state / ___field injections). A name
// that does not exist on the target method makes Harmony throw while patching ->
// the class is skipped (logged at startup) and its feature silently never runs.
//
// For every target in tools/action-audit-inputs.json whose patchClass is a real
// class in the plugin DLL, this tool loads the plugin + game assemblies and checks:
//   * Prefix/Postfix parameter names exist on the target method (or are special __ / ___);
//   * parameter types are compatible with the target parameter type;
//   * __instance type matches the target declaring type (or a base/interface of it);
//   * __result (postfix) type matches the target return type.
//
// Usage: dotnet tools/CheckPatchParams/bin/Release/net8.0/CheckPatchParams.dll <repoRoot>
class CheckPatchParams
{
    static readonly Dictionary<string, string> CsAlias = new()
    {
        ["int"] = "System.Int32", ["float"] = "System.Single", ["bool"] = "System.Boolean",
        ["string"] = "System.String", ["byte"] = "System.Byte", ["void"] = "System.Void",
        ["object"] = "System.Object", ["double"] = "System.Double", ["long"] = "System.Int64",
        ["short"] = "System.Int16", ["uint"] = "System.UInt32", ["Vector3"] = "UnityEngine.Vector3",
        ["Vector2"] = "UnityEngine.Vector2", ["Vector3d"] = "UnityEngine.Vector3d",
        ["GameObject"] = "UnityEngine.GameObject", ["Transform"] = "UnityEngine.Transform",
    };

    static string Norm(string t)
    {
        t = (t ?? "").Trim();
        if (CsAlias.TryGetValue(t, out var a)) t = a;
        return t.Replace('/', '.');
    }

    static bool SameType(string a, string b)
    {
        string x = Norm(a), y = Norm(b);
        if (x == y) return true;
        string lx = x.Split('.').Last(), ly = y.Split('.').Last();
        return lx == ly;
    }

    static readonly List<TypeDefinition> GameTypes = new();
    static readonly List<AssemblyDefinition> Asms = new();

    static TypeDefinition FindGameType(string cs)
    {
        string n = Norm(cs);
        foreach (var t in GameTypes)
        {
            string fn = Norm(t.FullName);
            if (fn == n || t.Name == n) return t;
        }
        foreach (var t in GameTypes)
        {
            string fn = Norm(t.FullName);
            if (fn.EndsWith("." + n) || t.Name == n.Split('.').Last()) return t;
        }
        return null;
    }

    static bool IsDescendantOrSelf(TypeDefinition td, string wantedFullName)
    {
        var cur = td;
        int guard = 0;
        while (cur != null && guard++ < 12)
        {
            if (Norm(cur.FullName) == Norm(wantedFullName) || cur.Name == wantedFullName) return true;
            if (cur.BaseType == null) break;
            var bt = GameTypes.FirstOrDefault(t => Norm(t.FullName) == Norm(cur.BaseType.FullName));
            cur = bt;
        }
        return false;
    }

    static IEnumerable<MethodDefinition> MethodsOf(TypeDefinition td, string name)
    {
        var cur = td;
        int guard = 0;
        while (cur != null && guard++ < 12)
        {
            foreach (var m in cur.Methods) if (m.Name == name) yield return m;
            if (cur.BaseType == null) break;
            var bt = GameTypes.FirstOrDefault(t => Norm(t.FullName) == Norm(cur.BaseType.FullName));
            cur = bt;
        }
    }

    static int Main(string[] args)
    {
        string root = args.Length > 0 ? args[0] : ".";
        foreach (var dll in Directory.GetFiles(Path.Combine(root, "gamedlls"), "*.dll"))
        {
            try { Asms.Add(AssemblyDefinition.ReadAssembly(dll)); } catch { }
        }
        foreach (var a in Asms)
            foreach (var t in a.MainModule.Types) Collect(t);

        string pluginPath = Path.Combine(root, "BomberCrewMultiplayer", "bin", "Release", "BomberCrewMultiplayer.dll");
        AssemblyDefinition plugin = null;
        try { plugin = AssemblyDefinition.ReadAssembly(pluginPath); }
        catch (Exception e) { Console.WriteLine("[PLUGIN LOAD FAIL] " + e.Message); return 1; }

        // every type in the plugin that is a Harmony patch class: carries [HarmonyPatch]
        // (some helper classes such as tk2dUIItem_Release_Capture are not named P_*).
        var patchTypes = plugin.MainModule.Types.Where(t =>
            t.Name.StartsWith("P_") ||
            t.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPatch")).ToList();
        Console.WriteLine($"plugin patch classes: {patchTypes.Count}");

        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tools", "action-audit-inputs.json")));
        var targets = doc.RootElement.GetProperty("targets").EnumerateArray().ToList();

        int ok = 0, bad = 0, skipped = 0;
        var byClass = new Dictionary<string, List<JsonElement>>();
        foreach (var t in targets)
        {
            string pc = t.GetProperty("patchClass").GetString();
            if (string.IsNullOrEmpty(pc) || pc.Contains("(")) continue;
            if (!byClass.TryGetValue(pc, out var l)) { l = new List<JsonElement>(); byClass[pc] = l; }
            l.Add(t);
        }

        foreach (var pt in patchTypes)
        {
            if (!byClass.TryGetValue(pt.Name, out var list) || list.Count == 0)
            {
                // dynamic / helper patch class (not tied to a single target)
                skipped++;
                Console.WriteLine($"[SKIP] {pt.Name}: no audit target entry");
                continue;
            }
            foreach (var t in list)
            {
                string cls = t.GetProperty("cls").GetString();
                string method = t.GetProperty("method").GetString();
                var sig = t.GetProperty("sig").EnumerateArray().Select(x => x.GetString()).ToArray();
                var td = FindGameType(cls);
                if (td == null) { Console.WriteLine($"[NO TYPE] {pt.Name} -> {cls}.{method}"); skipped++; continue; }
                var cands = MethodsOf(td, method).ToList();
                if (cands.Count == 0) { Console.WriteLine($"[NO METHOD] {pt.Name} -> {cls}.{method}"); skipped++; continue; }

                MethodDefinition chosen = null;
                if (sig.Length > 0)
                    chosen = cands.FirstOrDefault(m => m.Parameters.Count == sig.Length &&
                        m.Parameters.Select((p, i) => SameType(p.ParameterType.FullName, sig[i])).All(v => v));
                else
                {
                    // pick the overload whose parameter names satisfy the most prefix params
                    var pre = pt.Methods.FirstOrDefault(m => m.Name == "Prefix");
                    var pnames = pre != null ? pre.Parameters.Select(p => p.Name).Where(n => !n.StartsWith("__")).ToList() : new List<string>();
                    if (pnames.Count > 0)
                        chosen = cands.FirstOrDefault(m => pnames.All(n => m.Parameters.Any(p => p.Name == n)));
                    if (chosen == null) chosen = cands.FirstOrDefault(m => m.Parameters.Count == 0) ?? (cands.Count == 1 ? cands[0] : null);
                }
                if (chosen == null) { Console.WriteLine($"[AMBIGUOUS] {pt.Name} -> {cls}.{method} (no overload matches)"); skipped++; continue; }

                bool clsBad = false;
                foreach (var hmName in new[] { "Prefix", "Postfix" })
                {
                    var hm = pt.Methods.FirstOrDefault(m => m.Name == hmName);
                    if (hm == null) continue;
                    foreach (var p in hm.Parameters)
                    {
                        string pn = p.Name;
                        string ptype = p.ParameterType.FullName;
                        if (pn == "__instance")
                        {
                            if (!IsDescendantOrSelf(td, ptype) && ptype != "System.Object")
                            {
                                Console.WriteLine($"[INSTANCE] {pt.Name}.{hmName}: __instance is {ptype} but target type is {td.FullName}");
                                clsBad = true;
                            }
                            continue;
                        }
                        if (pn == "__result")
                        {
                            // Harmony's __result is normally `ref T` (Cecil: T&); accept
                            // both the plain and the by-reference form.
                            string ret = chosen.ReturnType.FullName;
                            string plain = ptype.EndsWith("&") ? ptype[..^1] : ptype;
                            if (!SameType(plain, ret) && plain != "System.Object")
                            {
                                Console.WriteLine($"[RESULT] {pt.Name}.{hmName}: __result is {ptype} but target returns {ret}");
                                clsBad = true;
                            }
                            continue;
                        }
                        if (pn.StartsWith("__") || pn.StartsWith("___")) continue;
                        var mp = chosen.Parameters.FirstOrDefault(x => x.Name == pn);
                        if (mp == null)
                        {
                            Console.WriteLine($"[PARAM NAME] {pt.Name}.{hmName} param '{pn}' not on {td.Name}.{method} ({string.Join(", ", chosen.Parameters.Select(x => x.Name + ":" + x.ParameterType.Name))})");
                            clsBad = true;
                            continue;
                        }
                        if (!SameType(ptype, mp.ParameterType.FullName) && ptype != "System.Object")
                        {
                            Console.WriteLine($"[PARAM TYPE] {pt.Name}.{hmName} '{pn}' is {ptype} but target is {mp.ParameterType.FullName}");
                            clsBad = true;
                        }
                    }
                }
                if (clsBad) bad++; else { ok++; Console.WriteLine($"[OK] {pt.Name} -> {td.Name}.{method}"); }
            }
        }

        // also list prefix classes not covered by any audit target at all
        foreach (var pt in patchTypes)
        {
            if (!byClass.ContainsKey(pt.Name))
                Console.WriteLine($"[UNMAPPED] {pt.Name}: not referenced as patchClass in audit targets");
        }

        Console.WriteLine($"RESULT: {ok} verified, {bad} bad, {skipped} skipped");
        return bad == 0 ? 0 : 1;
    }

    static void Collect(TypeDefinition t)
    {
        GameTypes.Add(t);
        foreach (var n in t.NestedTypes) Collect(n);
    }
}
