using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

// Generate MemberRefs with the .NET Framework runtime and the reference
// provider. Resolve the saved tokens on modern .NET with only the replacement.
static class ReferenceProbe
{
    const string Library = "System.Data.SqlServerCe";
    const string FileName = "ClientReferences.dll";
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static;

    static string Describe(MemberInfo member)
    {
        var type = member as Type;
        if (type != null)
        {
            var layout = type.StructLayoutAttribute;
            // Auto layout has no packing contract. Framework reports 8
            // for the unspecified default, while modern .NET reports 0.
            return type.FullName + " " + layout.Value + " " + layout.CharSet +
                (type.IsAutoLayout ? "" : " pack=" + layout.Pack) + " size=" + layout.Size;
        }
        string signature = member.DeclaringType.FullName + " " + member;
        var method = member as MethodBase;
        if (method == null) return signature + " " + ((FieldInfo)member).Attributes;
        // Legacy code access security declarations are specific to Framework.
        return signature + " " + method.CallingConvention + " " +
            (int)(method.Attributes & ~MethodAttributes.HasSecurity);
    }

    static void Export(string path, string directory)
    {
        var original = Assembly.LoadFrom(path);
        if (original.GetName().Name != Library || original.GetName().GetPublicKeyToken().Length == 0)
            throw new Exception("Expected a signed CE 4 reference assembly.");
        var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("ClientReferences"),
            AssemblyBuilderAccess.Save, directory);
        var module = assembly.DefineDynamicModule("ClientReferences", FileName);
        var references = new Dictionary<int, string>();
        foreach (var type in original.GetExportedTypes())
        {
            references.Add(module.GetTypeToken(type).Token, Describe(type));
            foreach (var method in type.GetMethods(Flags).Cast<MethodBase>().Concat(type.GetConstructors(Flags)))
            {
                if (!method.IsPublic && (type.IsSealed || !(method.IsFamily || method.IsFamilyOrAssembly) ||
                    method.Name == "Finalize")) continue;
                int token = method is ConstructorInfo
                    ? module.GetConstructorToken((ConstructorInfo)method).Token
                    : module.GetMethodToken((MethodInfo)method).Token;
                references.Add(token, Describe(method));
            }
            // Compilers inline constants. Their values belong to the contract test.
            foreach (var field in type.GetFields(Flags))
                if (field.IsPublic && !field.IsLiteral)
                    references.Add(module.GetFieldToken(field).Token, Describe(field));
        }
        assembly.Save(FileName);
        File.WriteAllLines(Path.Combine(directory, "tokens.txt"), references.Select(r => r.Key + " " + r.Value));
    }

    static void Verify(string directory)
    {
        var client = Assembly.LoadFrom(Path.Combine(directory, FileName));
        var target = client.GetReferencedAssemblies().Single(a => a.Name == Library);
        var provider = Assembly.Load(target);
        if (target.GetPublicKeyToken().Length == 0 || provider.GetName().GetPublicKeyToken().Length != 0 ||
            target.Version != provider.GetName().Version ||
            !string.Equals(provider.Location, Path.Combine(directory, Library + ".dll"), StringComparison.OrdinalIgnoreCase))
            throw new Exception("Expected a signed client reference and an unsigned provider at the same version.");
        int types = 0, methods = 0, fields = 0;
        foreach (string line in File.ReadAllLines(Path.Combine(directory, "tokens.txt")))
        {
            int space = line.IndexOf(' ');
            string expected = line.Substring(space + 1);
            MemberInfo member;
            try { member = client.ManifestModule.ResolveMember(int.Parse(line.Substring(0, space))); }
            catch (Exception ex) { throw new Exception("Failed to resolve " + expected, ex); }
            if (member.Module.Assembly != provider || Describe(member) != expected)
                throw new Exception("Expected " + expected + " but resolved " + Describe(member));
            if (member is Type) types++;
            else if (member is MethodBase) methods++;
            else if (member is FieldInfo) fields++;
        }
        Console.WriteLine("Resolved {0} types, {1} methods and constructors and {2} fields on .NET {3}.",
            types, methods, fields, Environment.Version);
        if (types != 58 || methods != 712 || fields != 21)
            throw new Exception("Unexpected CE 4 binary reference counts.");
    }

    static void Main(string[] args)
    {
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        if (args.Length == 1) Export(args[0], directory);
        else Verify(directory);
    }
}
