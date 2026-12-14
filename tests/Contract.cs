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

    // Exercise the CE error mapping without requiring a replication server.
    // These are synthetic inputs, not a reproduction of a live 25126 failure.
    internal static void CheckTransactionError()
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var ctor = typeof(SqlCeError).GetConstructors(instance).Single();
        var error = (SqlCeError)ctor.Invoke([25126, -2147467259, "Pending transaction", new string[3]]);
        var errors = (SqlCeErrorCollection)typeof(SqlCeErrorCollection).GetConstructors(instance).Single()
            .Invoke([new[] { error }]);
        var factory = typeof(SqlCeException).GetMethod("CreateException", BindingFlags.Static | BindingFlags.NonPublic)!;
        if (factory.Invoke(null, [errors]) is not SqlCeTransactionInProgressException ex ||
            ex.NativeError != 25126 || ex.Errors != errors || ex.Message != error.Message)
            throw new Exception("Incorrect transaction exception mapping.");
#pragma warning disable SYSLIB0050, SYSLIB0051
        var info = new System.Runtime.Serialization.SerializationInfo(ex.GetType(),
            new System.Runtime.Serialization.FormatterConverter());
        var context = new System.Runtime.Serialization.StreamingContext();
        ex.GetObjectData(info, context);
        var restore = ex.GetType().GetConstructors(instance).Single(c => c.IsFamily);
        var copy = (SqlCeTransactionInProgressException)restore.Invoke([info, context]);
        if (copy.NativeError != 25126 || copy.Errors != errors) throw new Exception("Transaction error round trip.");
#pragma warning restore SYSLIB0050, SYSLIB0051
    }

    internal static void Compare(bool detailed)
    {
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "SqlCe4.contract"));
        var actual = Describe().ToHashSet(StringComparer.Ordinal);
        var missing = expected.Except(actual).ToList();
        var extra = actual.Except(expected).ToList();
        Console.WriteLine($"CE 4 contract: {expected.Length} entries, {missing.Count} missing, {extra.Count} extra.");
        if (detailed || missing.Count != 0 || extra.Count != 0)
        {
            foreach (var line in missing) Console.WriteLine($"- {line}");
            foreach (var line in extra) Console.WriteLine($"+ {line}");
            if (missing.Count != 0 || extra.Count != 0)
                throw new Exception("Public API differs from the CE 4 reference contract.");
        }
    }
}
