using System.Globalization;

namespace System.Data.SqlServerCe;

public enum RepairOption
{
    DeleteCorruptedRows = 0,
    [Obsolete("This is deprecated, please use RecoverAllPossibleRows")]
    RecoverCorruptedRows = 1,
    RecoverAllPossibleRows = 1,
    RecoverAllOrFail = 2
}

public enum VerifyOption { Default, Enhanced }

public sealed class SqlCeEngine : IDisposable
{
    bool disposed;
    string connectionString = "";
    public string LocalConnectionString
    {
        get => connectionString;
        set
        {
            if (disposed) throw new ObjectDisposedException(nameof(SqlCeEngine));
            _ = new SqlCeConnectionStringBuilder(value ?? "");
            connectionString = value ?? "";
        }
    }

    public SqlCeEngine() { }
    public SqlCeEngine(string connectionString) => LocalConnectionString = connectionString;

    SqlCeConnectionStringBuilder Options()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var options = new SqlCeConnectionStringBuilder(LocalConnectionString);
        options.ValidateStorageOptions();
        options.CheckEncryptionPassword();
        if (string.IsNullOrEmpty(options.DataSource))
            throw new InvalidOperationException("Data Source is required.");
        options.DataSource = options.ExpandedDataSource();
        return options;
    }

    static void CheckWritable(SqlCeConnectionStringBuilder options)
    {
        if (options.FileMode == "Read Only")
            throw new SqlCeException(new SqlCeError(0, -2147217911, "Permission denied.", ["", "", ""]));
    }

    internal static int CreationLocale(SqlCeConnectionStringBuilder options)
    {
        int locale = options.InitialLcid;
        if (locale == -1)
        {
            locale = CultureInfo.CurrentCulture.LCID;
            // SQL CE expects a Windows sorting locale even on invariant hosts.
            if (locale is 127 or 4096) locale = 1033;
        }
        // CE also accepts the invariant and custom Windows locale identifiers.
        if (locale is 127 or 3072 or 4096 || Sdf.SortForLocale(locale) != TextSort.Fallback) return locale;
        if (locale > 0)
        {
            try
            {
                if (!CultureInfo.GetCultureInfo(locale).IsNeutralCulture) return locale;
            }
            catch (CultureNotFoundException) { }
        }
        var error = new SqlCeError(25033, -2147467259,
            $"The specified locale is not supported on this operating system. [ LCID = {locale} ]", ["", "", ""]);
        error.NumericErrorParameters[0] = locale;
        throw new SqlCeException(error);
    }

    public void CreateDatabase()
    {
        var options = Options();
        CheckWritable(options);
        var image = Sdf.Empty(CreationLocale(options), options);
        string target = Path.GetFullPath(options.DataSource);
        using var output = new DatabaseImageFile(target, new FileVersion(image));
        output.Publish();
    }

    public void Upgrade() => Upgrade("");

    public void Upgrade(string destConnectionString) =>
        Rewrite(string.IsNullOrEmpty(destConnectionString) ? null : destConnectionString, upgrade: true);

    public void Compact(string? connectionString) => Rewrite(connectionString);

    public void Shrink() => Rewrite(null, shrink: true);

    public void Repair(string? connectionString, RepairOption options)
    {
        if (!Enum.IsDefined(options)) throw new ArgumentOutOfRangeException(nameof(options));
        try { Rewrite(connectionString, repair: options); }
        catch (InvalidDataException) when (options == RepairOption.RecoverAllOrFail)
        {
            throw new SqlCeException(new SqlCeError(25142, -2147467259,
                "The repair of the source database results in potential data loss. Full recovery is not possible.",
                ["", "", ""]));
        }
    }

    void Rewrite(string? connectionString, bool upgrade = false, bool shrink = false, RepairOption? repair = null)
    {
        var source = Options();
        var destination = connectionString == null ? source : new SqlCeConnectionStringBuilder(connectionString);
        if (destination.DataSource.Length == 0) destination.DataSource = source.DataSource;
        else if (destination != source) destination.DataSource = destination.ExpandedDataSource();
        // Compact(null) uses the default output cipher even when the
        // source specified Engine Default. Shrink keeps the original pages.
        if (connectionString == null && !shrink && !upgrade && repair == null && source.EncryptionMode != null)
        {
            destination = new SqlCeConnectionStringBuilder(source.ConnectionString);
            destination.Remove("Encryption Mode");
        }
        // Compact(null) uses the engine string as its destination. An
        // explicit case setting there requests an in-place index rebuild.
        if (connectionString == null && (upgrade || repair != null)) destination.Remove("Case Sensitive");
        destination.ValidateStorageOptions();
        destination.CheckEncryptionPassword();
        CheckWritable(destination);
        string target = Path.GetFullPath(destination.DataSource);
        bool replace = string.Equals(target, Path.GetFullPath(source.DataSource),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (replace) CheckWritable(source);
        else if (repair != null && File.Exists(target))
            throw new SqlCeException(new SqlCeError(25114, -2147217897,
                $"File already exists. Try using a different database name. [ File name = {target} ]", [target, "", ""]));
        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        using var gate = new SqlCeConnection.PublicationGate(Path.GetFullPath(source.DataSource),
            source.FileAccessRetryTimeout * 1000);
        using var input = new FileStream(source.DataSource, FileMode.Open, FileAccess.Read, FileShare.None);
        if (input.Length > source.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
        var bytes = PageImage.Read(input, source);
        using var cache = bytes.Cache;
        var old = repair is { } policy ? Sdf.OpenForRepair(bytes, source, policy) : new Sdf(bytes, source, upgrade);
        var image = shrink ? old.PackPages() : old.Rebuild(destination, useCreationDefault: !upgrade && repair == null);
        if (image.Length > destination.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
        var validated = new Sdf(image, destination);
        if (repair != null) validated.VerifyRows();
        using var output = new DatabaseImageFile(target, new FileVersion(image), replace ? input : null);
        if (replace)
        {
            input.Dispose();
            SqlCeConnection.ReplaceFile(output, new FileVersion(bytes), source.FileAccessRetryTimeout);
        }
        else output.Publish();
    }

    public bool Verify() => Verify(VerifyOption.Default);

    public bool Verify(VerifyOption option)
    {
        if (!Enum.IsDefined(option)) throw new ArgumentOutOfRangeException(nameof(option));
        var options = Options();
        try
        {
            using var stream = File.OpenRead(options.DataSource);
            var bytes = PageImage.Read(stream, options);
            using var cache = bytes.Cache;
            var database = new Sdf(bytes, options);
            if (option == VerifyOption.Enhanced) database.VerifyRows();
            return true;
        }
        catch (InvalidDataException) { return false; }
        catch (FileNotFoundException) { return false; }
        catch (SqlCeException e) when (e.NativeError == 25028) { return false; }
    }

    public void Dispose()
    {
        connectionString = "";
        disposed = true;
    }
}
