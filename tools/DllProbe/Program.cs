using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 1) { Console.WriteLine("usage: DllProbe <assembly.dll> [typeNameContains]"); return 2; }

        // --strings <assembly.dll> <outFile> : dump every ldstr literal (UTF-8 lines)
        if (args[0] == "--strings" && args.Length >= 3)
        {
            var set = new HashSet<string>();
            using (var a2 = AssemblyDefinition.ReadAssembly(args[1]))
            {
                foreach (var t in AllTypes(a2.MainModule))
                    foreach (var m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        foreach (var ins in m.Body.Instructions)
                            if (ins.OpCode == OpCodes.Ldstr) set.Add((string)ins.Operand);
                    }
            }
            System.IO.File.WriteAllLines(args[2], set.OrderBy(x => x));
            Console.WriteLine("ldstr literals: " + set.Count);
            return 0;
        }

        string path = args[0];
        string filter = args.Length > 1 ? args[1] : null;
        using (var asm = AssemblyDefinition.ReadAssembly(path))
        {
            foreach (var type in AllTypes(asm.MainModule))
            {
                if (filter != null && !type.FullName.Contains(filter)) continue;
                Console.WriteLine("### TYPE " + type.FullName + (type.BaseType != null ? " : " + type.BaseType.Name : ""));
                foreach (var f in type.Fields)
                    Console.WriteLine("   field " + f.FieldType.Name + " " + f.Name);
                foreach (var m in type.Methods)
                {
                    Console.WriteLine("   method " + m.Name + "(" + string.Join(", ", m.Parameters.Select(p => p.ParameterType.Name)) + ")");
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Ldstr) Console.WriteLine("        ldstr \"" + ins.Operand + "\""); else if (ins.OpCode == OpCodes.Ldc_I4 || ins.OpCode == OpCodes.Ldc_I4_S || ins.OpCode == OpCodes.Ldc_I4_M1 || ins.OpCode == OpCodes.Ldc_I4_0 || ins.OpCode == OpCodes.Ldc_I4_1 || ins.OpCode == OpCodes.Ldc_I4_2 || ins.OpCode == OpCodes.Ldc_I4_3 || ins.OpCode == OpCodes.Ldc_I4_4 || ins.OpCode == OpCodes.Ldc_I4_5 || ins.OpCode == OpCodes.Ldc_I4_6 || ins.OpCode == OpCodes.Ldc_I4_7 || ins.OpCode == OpCodes.Ldc_I4_8) Console.WriteLine("        " + ins.OpCode.Name + " " + ins.Operand);
                        else if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Newobj)
                            Console.WriteLine("        " + ins.OpCode.Name + " " + Shorten(ins.Operand));
                    }
                }
            }
        }
        return 0;
    }
    private static string Shorten(object operand)
    {
        if (operand is MethodReference m) return (m.DeclaringType != null ? m.DeclaringType.Name : "?") + "::" + m.Name;
        return Convert.ToString(operand);
    }
    private static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module)
    {
        foreach (var t in module.Types) foreach (var x in Flatten(t)) yield return x;
    }
    private static IEnumerable<TypeDefinition> Flatten(TypeDefinition type)
    {
        yield return type;
        foreach (var n in type.NestedTypes) foreach (var x in Flatten(n)) yield return x;
    }
}

