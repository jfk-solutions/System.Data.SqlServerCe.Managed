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

#if NET
    static string Accessor(MethodInfo? method)
#else
    static string Accessor(MethodInfo method)
#endif
    {
        return method == null ? "-" : method.Name;
    }

    // Compare designer metadata without loading localized resource strings.
    // CE uses private resource attributes for categories and descriptions.
    static IEnumerable<string> Attributes(Type type, MemberInfo member)
    {
        string prefix = type.FullName + " attribute " + (member == type ? "type" : member.ToString()) + " ";
        foreach (var attribute in CustomAttributeData.GetCustomAttributes(member))
        {
            var name = attribute.AttributeType.FullName;
            var args = attribute.ConstructorArguments;
            switch (name)
            {
                case "System.Data.SqlServerCe.ResCategoryAttribute":
                case "System.ComponentModel.CategoryAttribute":
                    string category = args[0].Value as string ?? "";
                    if (name == "System.Data.SqlServerCe.ResCategoryAttribute" &&
                        category.StartsWith("DataCategory_", StringComparison.Ordinal))
                        category = category.Substring("DataCategory_".Length);
                    yield return prefix + "category=" + category;
                    break;
                case "System.Data.SqlServerCe.ResDescriptionAttribute":
                case "System.ComponentModel.DescriptionAttribute":
                    yield return prefix + "description=" + !string.IsNullOrWhiteSpace(args[0].Value as string);
                    break;
                case "System.ObsoleteAttribute":
                    // .NET marks formatter serialization overrides as obsolete.
                    if (member.Name == "GetObjectData" && typeof(Exception).IsAssignableFrom(type)) break;
                    goto case "System.Reflection.DefaultMemberAttribute";
                case "System.Reflection.DefaultMemberAttribute":
                case "System.ComponentModel.BrowsableAttribute":
                case "System.ComponentModel.DefaultPropertyAttribute":
                case "System.ComponentModel.DisplayNameAttribute":
                case "System.ComponentModel.PasswordPropertyTextAttribute":
                case "System.ComponentModel.RefreshPropertiesAttribute":
                case "System.ComponentModel.TypeConverterAttribute":
                case "System.Data.Common.DbProviderSpecificTypePropertyAttribute":
                    yield return prefix + name + "=" + string.Join(",", args.Select(arg =>
                        Convert.ToString(arg.Value, System.Globalization.CultureInfo.InvariantCulture)));
                    break;
            }
        }
    }

    static IEnumerable<string> Members(Type type)
    {
        string prefix = type.FullName + " ";
        yield return prefix + "layout=" + (int)(type.Attributes & TypeAttributes.LayoutMask) +
            " serializable=" + (type.IsEnum || typeof(Delegate).IsAssignableFrom(type) || type.IsDefined(typeof(SerializableAttribute), false)) +
            " flags=" + type.IsDefined(typeof(FlagsAttribute), false);
        foreach (var field in type.GetFields(Flags))
            yield return prefix + "field " + field + " attributes=" + field.Attributes;
        foreach (var property in type.GetProperties(Flags))
            yield return prefix + "property " + property + " read=" + Accessor(property.GetGetMethod()) +
                " write=" + Accessor(property.GetSetMethod());
        foreach (var item in type.GetEvents(Flags))
            yield return prefix + "event " + item.Name + " " + item.EventHandlerType +
                " add=" + Accessor(item.GetAddMethod()) + " remove=" + Accessor(item.GetRemoveMethod());
        if (type.IsSealed) yield break;
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(hidden).Cast<MethodBase>().Concat(type.GetConstructors(hidden)))
            // The managed reader owns no native handle and inherits finalization.
            if ((method.IsFamily || method.IsFamilyOrAssembly) && method.Name != "Finalize")
                yield return prefix + "protected " + method + " attributes=" + (int)method.Attributes;
    }

    static IEnumerable<string> Describe()
    {
        foreach (var type in typeof(SqlCeConnection).Assembly.GetExportedTypes())
        {
            foreach (var entry in Members(type)) yield return entry;
            foreach (var entry in Attributes(type, type)) yield return entry;
            foreach (var member in type.GetMembers(Flags))
                foreach (var entry in Attributes(type, member)) yield return entry;
            if (type.IsEnum) yield return type.FullName + " underlying=" + Enum.GetUnderlyingType(type);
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
                    " newslot=" + ((method.Attributes & MethodAttributes.NewSlot) != 0) +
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
        Console.WriteLine("Matched {0} CE 4 API metadata entries.", actual.Length);
    }
}
