using System.Data.SqlServerCe;
using System.Reflection;

internal static class Contract
{
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.DeclaredOnly |
        BindingFlags.Instance | BindingFlags.Static;

    static IEnumerable<string> Describe()
    {
        foreach (var type in typeof(SqlCeConnection).Assembly.GetExportedTypes())
        {
            string? name = type.FullName;
            yield return $"type {name} : {type.BaseType?.FullName}";
            foreach (var method in type.GetMethods(Flags).Cast<MethodBase>().Concat(type.GetConstructors(Flags)))
                yield return $"{name} {method}";
            foreach (var field in type.GetFields(Flags))
                yield return field.IsLiteral ? $"{name} {field} = {field.GetRawConstantValue()}" : $"{name} {field}";
        }
    }

    internal static void Compare(bool detailed)
    {
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "SqlCe4.contract"));
        var actual = Describe().ToHashSet(StringComparer.Ordinal);
        var missing = expected.Except(actual).ToList();
        var extra = actual.Except(expected).ToList();
        Console.WriteLine($"CE 4 contract: {expected.Length} entries, {missing.Count} missing, {extra.Count} extra.");
        if (detailed)
        {
            foreach (var line in missing) Console.WriteLine($"- {line}");
            foreach (var line in extra) Console.WriteLine($"+ {line}");
        }
    }
}
