using System.Collections;
using System.ComponentModel;
using System.ComponentModel.Design.Serialization;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace System.Data.SqlServerCe;

[DefaultProperty(nameof(DataSource))]
[TypeConverter(typeof(SqlCeConnectionStringBuilderConverter))]
public sealed class SqlCeConnectionStringBuilder : DbConnectionStringBuilder
{
    static readonly Dictionary<string, object?> Defaults = new()
    {
        ["Autoshrink Threshold"] = 60,
        ["Case Sensitive"] = false,
        ["Data Source"] = "",
        ["Default Lock Escalation"] = 100,
        ["Default Lock Timeout"] = 5000,
        ["Encrypt Database"] = false,
        ["Encryption Mode"] = null,
        ["Enlist"] = true,
        ["File Access Retry Timeout"] = 0,
        ["Mode"] = "Read Write",
        ["Flush Interval"] = 10,
        ["Locale Identifier"] = -1,
        ["Max Buffer Size"] = 4096,
        ["Max Database Size"] = 256,
        ["Password"] = "",
        ["Persist Security Info"] = false,
        ["Temp File Max Size"] = 256,
        ["Temp File Directory"] = null,
    };

    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DataSource"] = "Data Source",
        ["Pwd"] = "Password",
        ["SSCE:Database Password"] = "Password",
        ["LCID"] = "Locale Identifier",
        ["Initial LCID"] = "Locale Identifier",
        ["File Mode"] = "Mode",
        ["SSCE:Default Lock Timeout"] = "Default Lock Timeout",
        ["Encrypt"] = "Encrypt Database"
    };

    static SqlCeConnectionStringBuilder()
    {
        foreach (string key in Defaults.Keys)
            if (RemoteKey(key).StartsWith("ssce:", StringComparison.Ordinal))
                Aliases[RemoteKey(key)] = key;
    }

    static string RemoteKey(string key) => key switch
    {
        "Data Source" or "Enlist" or "File Access Retry Timeout" or "Locale Identifier"
            or "Persist Security Info" => key.ToLowerInvariant(),
        "Password" => "ssce:database password",
        _ => "ssce:" + key.ToLowerInvariant()
    };

    internal string RemoteConnectionString()
    {
        var result = new System.Text.StringBuilder();
        foreach (string key in Defaults.Keys)
        {
            if (key != "Data Source" && !ShouldSerialize(key)) continue;
            object value = key == "Data Source" ? ExpandedDataSource() : this[key];
            result.Append(RemoteKey(key)).Append('=').Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append(';');
        }
        return result.ToString();
    }

    public SqlCeConnectionStringBuilder() { }
    public SqlCeConnectionStringBuilder(string connectionString) => ConnectionString = connectionString;
    public override bool IsFixedSize => true;
    public override ICollection Keys => Array.AsReadOnly(Defaults.Keys.ToArray());
    public override ICollection Values => Array.AsReadOnly(Defaults.Keys.Select(k => this[k]).ToArray());

    static string? Resolve(string keyword)
    {
        ArgumentNullException.ThrowIfNull(keyword);
        return Aliases.TryGetValue(keyword, out var key) ? key :
            Defaults.Keys.FirstOrDefault(k => k.Equals(keyword, StringComparison.OrdinalIgnoreCase));
    }

    static string Canonical(string keyword) =>
        Resolve(keyword) ?? throw new ArgumentException($"Keyword not supported: '{keyword}'.");

    public override bool ContainsKey(string keyword) => Resolve(keyword) != null;
    public override bool ShouldSerialize(string keyword) => Resolve(keyword) is string key && base.ContainsKey(key);
    public override bool Remove(string keyword) => Resolve(keyword) is string key && base.Remove(key);
    public override void Clear() => base.Clear();

    public override bool TryGetValue(string keyword, [NotNullWhen(true)] out object? value)
    {
        var key = Resolve(keyword);
        value = key == null ? null : this[key];
        return key != null;
    }

    [AllowNull]
    public override object this[string keyword]
    {
        get
        {
            string key = Canonical(keyword);
            return base.TryGetValue(key, out var value) ? ConvertOption(key, value) : Defaults[key]!;
        }
        set
        {
            string key = Canonical(keyword);
            if (value == null) { Remove(key); return; }
            var converted = ConvertOption(key, value);
            if (key == "Encryption Mode")
                converted = ((string)converted).ToUpperInvariant() switch
                {
                    "ENGINE DEFAULT" => "Engine Default",
                    "PLATFORM DEFAULT" => "Platform Default",
                    _ => throw new ArgumentException($"Invalid 'Encryption Mode' value in the connection string: {value}.")
                };
            if (key == "Mode")
                converted = ((string)converted).ToUpperInvariant() switch
                {
                    "READ WRITE" => "Read Write", "READ ONLY" => "Read Only",
                    "EXCLUSIVE" => "Exclusive", "SHARED READ" => "Shared Read",
                    _ => throw new ArgumentException("Invalid Mode value.")
                };
            if (converted is int number)
            {
                var (min, max) = key switch
                {
                    "Autoshrink Threshold" => (0, 100),
                    "Default Lock Escalation" => (50, int.MaxValue),
                    "Default Lock Timeout" or "Locale Identifier" => (0, int.MaxValue),
                    "File Access Retry Timeout" => (0, 30),
                    "Flush Interval" => (1, 1000),
                    "Max Buffer Size" => (256, 262140),
                    "Max Database Size" or "Temp File Max Size" => (16, 4091),
                    _ => throw new InvalidOperationException(key)
                };
                if (number < min || number > max)
                    throw new ArgumentException($"The specified value for the parameter {key} is invalid. " +
                        $"The valid range of the value for the parameter is from {min} to {max}.");
            }
            base[key] = converted;
        }
    }

    static object ConvertOption(string key, object value) => Defaults[key] switch
    {
        int => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        bool when value is string text => ParseBoolean(text),
        bool => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };


    static bool ParseBoolean(string text)
    {
        if (bool.TryParse(text, out bool result)) return result;
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
        return bool.Parse(text);
    }

    internal string ExpandedDataSource()
    {
        const string prefix = "|DataDirectory|";
        string value = DataSource;
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return value;
        string? root = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
        if (string.IsNullOrEmpty(root)) root = AppContext.BaseDirectory;
        string relative = value[prefix.Length..].TrimStart('\\', '/');
        return Path.Combine(root, relative.Replace('\\', Path.DirectorySeparatorChar));
    }

    internal void CheckEncryptionPassword()
    {
        if (EncryptionMode != null && Password.Length == 0)
            throw new SqlCeException(new SqlCeError(25079, -2147467259,
                "A password must be specified when a database is created by using encryption.", ["", "", ""]));
    }

    internal void ValidateStorageOptions()
    {
        if (Password.Length > 40 || Password.Contains('\0')) throw new ArgumentException("Invalid password length or character.");
        if (Encrypt && EncryptionMode == null && Password.Length == 0) throw new ArgumentException("Encryption requires a password.");
        foreach (string key in Defaults.Keys)
            if (ShouldSerialize(key) && key is not ("Autoshrink Threshold" or "Data Source" or "Case Sensitive" or "Locale Identifier" or "Password" or "Encrypt Database" or "Encryption Mode" or "Persist Security Info" or "Max Database Size"
                or "Enlist" or "Mode" or "Max Buffer Size" or "Flush Interval" or "Default Lock Timeout" or "File Access Retry Timeout" or "Temp File Directory") &&
                !Equals(this[key], Defaults[key]))
                throw new NotSupportedException($"Unsupported connection option '{key}'.");
    }


    [Description("Percentage of free space at which automatic shrinking is requested.")]
    [DisplayName("Autoshrink Threshold"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public int AutoshrinkThreshold { get => (int)this["Autoshrink Threshold"]; set => this["Autoshrink Threshold"] = value; }

    [Description("Use case-sensitive comparisons when creating the database.")]
    [DisplayName("Case Sensitive"), Category("Initialization"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    public bool CaseSensitive { get => (bool)this["Case Sensitive"]; set => this["Case Sensitive"] = value; }

    [Description("Path to the SQL Server Compact database file.")]
    [DisplayName("Data Source"), Category("Source"), RefreshProperties(RefreshProperties.All)]
    public string DataSource { get => (string)this["Data Source"]; set => this["Data Source"] = value; }

    [Description("Number of locks at which lock escalation is requested.")]
    [DisplayName("Default Lock Escalation"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public int DefaultLockEscalation { get => (int)this["Default Lock Escalation"]; set => this["Default Lock Escalation"] = value; }

    [Description("Time in milliseconds to wait for a lock.")]
    [DisplayName("Default Lock Timeout"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public int DefaultLockTimeout { get => (int)this["Default Lock Timeout"]; set => this["Default Lock Timeout"] = value; }

    [Description("Request encryption when creating the database.")]
    [DisplayName("Encrypt Database"), Category("Security"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    public bool Encrypt { get => (bool)this["Encrypt Database"]; set => this["Encrypt Database"] = value; }

    [Description("Encryption mode for a password-protected database.")]
    [DisplayName("Encryption Mode"), Category("Security"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    [TypeConverter(typeof(EncryptionModeConverter))]
    public string? EncryptionMode { get => (string?)this["Encryption Mode"]; set => this["Encryption Mode"] = value; }

    [Description("Automatically enlist the connection in an ambient transaction.")]
    [DisplayName("Enlist"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    public bool Enlist { get => (bool)this["Enlist"]; set => this["Enlist"] = value; }

    [Description("Time in seconds to retry opening a file that is in use.")]
    [DisplayName("File Access Retry Timeout"), Category("Initialization"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    public int FileAccessRetryTimeout { get => (int)this["File Access Retry Timeout"]; set => this["File Access Retry Timeout"] = value; }

    [Description("Access and sharing mode for the database file.")]
    [DisplayName("Mode"), Category("Source"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    public string FileMode { get => (string)this["Mode"]; set => this["Mode"] = value; }

    [Description("Delay in seconds before writing pending changes to disk.")]
    [DisplayName("Flush Interval"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public int FlushInterval { get => (int)this["Flush Interval"]; set => this["Flush Interval"] = value; }

    [Description("Locale identifier used to create the database.")]
    [DisplayName("Locale Identifier"), Category("Initialization"), RefreshProperties(RefreshProperties.All)]
    [Browsable(false)]
    public int InitialLcid { get => (int)this["Locale Identifier"]; set => this["Locale Identifier"] = value; }

    [Description("Maximum size of the page buffer in kilobytes.")]
    [DisplayName("Max Buffer Size"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public int MaxBufferSize { get => (int)this["Max Buffer Size"]; set => this["Max Buffer Size"] = value; }

    [Description("Maximum size of the database file in megabytes.")]
    [DisplayName("Max Database Size"), Category("Source"), RefreshProperties(RefreshProperties.All)]
    public int MaxDatabaseSize { get => (int)this["Max Database Size"]; set => this["Max Database Size"] = value; }

    [Description("Password for the database file.")]
    [DisplayName("Password"), Category("Security"), RefreshProperties(RefreshProperties.All)]
    [PasswordPropertyText(true)]
    public string Password { get => (string)this["Password"]; set => this["Password"] = value; }

    [Description("Keep sensitive connection information available after opening the connection.")]
    [DisplayName("Persist Security Info"), Category("Security"), RefreshProperties(RefreshProperties.All)]
    public bool PersistSecurityInfo { get => (bool)this["Persist Security Info"]; set => this["Persist Security Info"] = value; }

    [Description("Maximum size of the temporary database in megabytes.")]
    [DisplayName("Temp File Max Size"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public int TempFileMaxSize { get => (int)this["Temp File Max Size"]; set => this["Temp File Max Size"] = value; }

    [Description("Directory for temporary database files.")]
    [DisplayName("Temp File Directory"), Category("Advanced"), RefreshProperties(RefreshProperties.All)]
    public string? TempFilePath { get => (string?)this["Temp File Directory"]; set => this["Temp File Directory"] = value; }

    sealed class SqlCeConnectionStringBuilderConverter : ExpandableObjectConverter
    {
        public override bool CanConvertTo(ITypeDescriptorContext? context, Type? destinationType) =>
            destinationType == typeof(InstanceDescriptor) || base.CanConvertTo(context, destinationType);

        public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture,
            object? value, Type destinationType)
        {
            ArgumentNullException.ThrowIfNull(destinationType);
            if (destinationType == typeof(InstanceDescriptor) && value is SqlCeConnectionStringBuilder builder)
                return new InstanceDescriptor(typeof(SqlCeConnectionStringBuilder).GetConstructor([typeof(string)]),
                    new[] { builder.ConnectionString });
            return base.ConvertTo(context, culture, value, destinationType);
        }
    }

    sealed class EncryptionModeConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
            new(new[] { "Engine Default", "Platform Default" });
    }
}
