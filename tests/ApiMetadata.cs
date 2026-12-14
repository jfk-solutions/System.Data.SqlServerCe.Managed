using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.IO;
using System.Linq;
using System.Reflection;

// Compile this same probe against both assemblies. Compare the interfaces
// introduced by each provider type, excluding additions to framework bases
// such as IAsyncDisposable on modern DbConnection.
public static class ApiMetadata
{
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.DeclaredOnly |
        BindingFlags.Instance | BindingFlags.Static;

    static IEnumerable<string> Describe()
    {
        foreach (var type in typeof(SqlCeConnection).Assembly.GetExportedTypes())
        {
            var inherited = type.BaseType == null ? Type.EmptyTypes : type.BaseType.GetInterfaces();
            var contracts = type.GetInterfaces().Except(inherited).Select(i => i.FullName)
                .OrderBy(n => n, StringComparer.Ordinal);
            yield return type.FullName + " sealed=" + type.IsSealed + " abstract=" + type.IsAbstract +
                " interfaces=" + string.Join(",", contracts);
            foreach (var method in type.GetMethods(Flags).Cast<MethodBase>().Concat(type.GetConstructors(Flags)))
            {
                var parameters = method.GetParameters().Select(p => p.Name + ":" + p.Attributes +
                    (p.IsDefined(typeof(ParamArrayAttribute), false) ? ":params" : ""));
                yield return type.FullName + " " + method + " static=" + method.IsStatic +
                    " virtual=" + method.IsVirtual + " final=" + method.IsFinal + " abstract=" + method.IsAbstract +
                    " parameters=" + string.Join(",", parameters);
            }
        }
    }

    public static void Export(string path)
    {
        File.WriteAllLines(path, Describe().OrderBy(line => line, StringComparer.Ordinal));
    }

    public static void Compare(string path)
    {
        var expected = File.ReadAllLines(path);
        var actual = Describe().OrderBy(line => line, StringComparer.Ordinal).ToArray();
        if (!expected.SequenceEqual(actual))
            throw new Exception("Public API metadata differs from CE 4.\n" +
                string.Join("\n", expected.Except(actual).Select(s => "- " + s)
                    .Concat(actual.Except(expected).Select(s => "+ " + s))));
        Console.WriteLine("Matched {0} CE 4 type and method metadata entries.", actual.Length);
    }
}
