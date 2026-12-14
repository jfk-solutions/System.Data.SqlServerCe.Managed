using System;
using System.Data.SqlServerCe;
using System.IO;
using System.ComponentModel;

public static class DataDirectoryTests
{
    public static void Run()
    {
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
