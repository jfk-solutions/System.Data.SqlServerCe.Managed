using System;
using System.Data.SqlServerCe;
using System.IO;
using System.ComponentModel;
using System.ComponentModel.Design.Serialization;
using System.Data.Common;

public static class DataDirectoryTests
{
    public static void CheckDesignTime()
    {
        var builder = new SqlCeConnectionStringBuilder();
        var converter = TypeDescriptor.GetConverter(builder);
        if (!converter.GetPropertiesSupported() || converter.GetCreateInstanceSupported() ||
            !converter.CanConvertTo(typeof(InstanceDescriptor)) || converter.CanConvertFrom(typeof(string)))
            throw new Exception("Unexpected builder conversion capabilities.");
        foreach (string text in new[] { "", "Data Source='a;b.sdf';Flush Interval=7;Password='p;q'" })
        {
            builder.ConnectionString = text;
            string expected = builder.ConnectionString;
            var descriptor = converter.ConvertTo(builder, typeof(InstanceDescriptor)) as InstanceDescriptor;
            if (descriptor == null || !descriptor.IsComplete || descriptor.Arguments.Count != 1 ||
                descriptor.MemberInfo != typeof(SqlCeConnectionStringBuilder).GetConstructor(new[] { typeof(string) }) ||
                converter.ConvertToString(builder) != expected)
                throw new Exception("Missing builder constructor descriptor.");
            builder.Clear();
            var restored = descriptor.Invoke() as SqlCeConnectionStringBuilder;
            if (restored == null || restored.ConnectionString != expected)
                throw new Exception("Builder descriptor lost its original settings.");
        }
        var descriptors = TypeDescriptor.GetProperties(builder);
        foreach (var property in typeof(SqlCeConnectionStringBuilder).GetProperties(
            System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Instance))
        {
            if (!property.IsDefined(typeof(DisplayNameAttribute), false)) continue;
            var item = descriptors[property.Name];
            if (item == null || string.IsNullOrWhiteSpace(item.Description))
                throw new Exception("Missing description for " + property.Name);
        }
        var sqlType = TypeDescriptor.GetProperties(new SqlCeParameter())["SqlDbType"];
        var marker = sqlType == null ? null : sqlType.Attributes[typeof(DbProviderSpecificTypePropertyAttribute)]
            as DbProviderSpecificTypePropertyAttribute;
        if (marker == null || !marker.IsProviderSpecificTypeProperty)
            throw new Exception("Missing provider-specific parameter type.");
    }

    public static void Run()
    {
        CheckDesignTime();
        var builder = new SqlCeConnectionStringBuilder();
        var properties = TypeDescriptor.GetProperties(builder);
        var primary = TypeDescriptor.GetDefaultProperty(builder);
        var password = properties["Password"];
        var mode = properties["EncryptionMode"];
        if (primary == null || primary.Name != "DataSource" || primary.DisplayName != "Data Source" ||
            password == null || !password.Attributes.Contains(PasswordPropertyTextAttribute.Yes) ||
            mode == null || mode.IsBrowsable || !mode.Converter.GetStandardValuesSupported() ||
            mode.Converter.GetStandardValuesExclusive()) throw new Exception("Connection property descriptors.");
        var modes = mode.Converter.GetStandardValues(null);
        if (modes == null || modes.Count != 2 || !Equals(modes[0], "Engine Default") ||
            !Equals(modes[1], "Platform Default")) throw new Exception("Encryption mode choices.");
        var domain = AppDomain.CurrentDomain;
        var previous = domain.GetData("DataDirectory");
        string root = Path.Combine(Path.GetTempPath(), "ce directory " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string token = @"|DataDirectory|\source.sdf";
            const string cs = "Data Source=" + token;
            const string copy = "Data Source=|datadirectory|copy.sdf";
            using (var engine = new SqlCeEngine(cs))
            using (var connection = new SqlCeConnection(cs))
            {
                domain.SetData("DataDirectory", root);
                engine.CreateDatabase();
                connection.Open();
                if (connection.DataSource != token || !File.Exists(Path.Combine(root, "source.sdf")))
                    throw new Exception("Unexpected DataDirectory expansion.");
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "CREATE TABLE Sample (Id int)";
                    command.ExecuteNonQuery();
                    command.CommandText = "INSERT INTO Sample VALUES (42)";
                    command.ExecuteNonQuery();
                }
                connection.Close();
                if (!engine.Verify()) throw new Exception("DataDirectory verification failed.");
                engine.Compact(copy);
            }
            using (var connection = new SqlCeConnection(copy))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = "SELECT Id FROM Sample";
                if (!object.Equals(command.ExecuteScalar(), 42) || !File.Exists(Path.Combine(root, "copy.sdf")))
                    throw new Exception("Unexpected DataDirectory copy.");
            }
        }
        finally
        {
            domain.SetData("DataDirectory", previous);
            Directory.Delete(root, true);
        }
    }
}
