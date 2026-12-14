using System.Globalization;

namespace System.Data.SqlServerCe;

public enum RepairOption
{
    DeleteCorruptedRows = 0,
    [Obsolete("Use RecoverAllPossibleRows instead.")]
    RecoverCorruptedRows = 1,
    RecoverAllPossibleRows = 1,
    RecoverAllOrFail = 2
}

public enum VerifyOption { Default, Enhanced }

public sealed class SqlCeEngine : IDisposable
{
    bool disposed;
    public string LocalConnectionString { get; set; } = "";

    public SqlCeEngine() { }
    public SqlCeEngine(string connectionString) => LocalConnectionString = connectionString;

    SqlCeConnectionStringBuilder Options()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var options = new SqlCeConnectionStringBuilder(LocalConnectionString);
        options.ValidateStorageOptions();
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

    public void CreateDatabase()
    {
        var options = Options();
        CheckWritable(options);
        int locale = options.InitialLcid;
        if (locale == -1)
        {
            locale = CultureInfo.CurrentCulture.LCID;
            // SQL CE expects a Windows sorting locale even on invariant hosts.
            if (locale is 127 or 4096) locale = 1033;
        }
        else if (locale <= 0 || locale is 127 or 4096)
            throw new ArgumentOutOfRangeException(nameof(options.InitialLcid));
        var image = Sdf.Empty(locale, options.Password);
        string target = Path.GetFullPath(options.DataSource);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            stream.Write(image);
            stream.Flush(true);
            stream.Dispose();
            File.Move(temp, target);
        }
        finally
        {
            stream.Dispose();
            File.Delete(temp);
        }
    }

    public void Upgrade() => Upgrade("");

    public void Upgrade(string destinationConnectionString) =>
        Rewrite(string.IsNullOrEmpty(destinationConnectionString) ? null : destinationConnectionString, upgrade: true);

    public void Compact(string? destinationConnectionString) => Rewrite(destinationConnectionString);

    public void Shrink() => Rewrite(null, shrink: true);

    public void Repair(string? destinationConnectionString, RepairOption repairOption)
    {
        if (!Enum.IsDefined(repairOption)) throw new ArgumentOutOfRangeException(nameof(repairOption));
        try { Rewrite(destinationConnectionString, repair: repairOption); }
        catch (InvalidDataException) when (repairOption == RepairOption.RecoverAllOrFail)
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
        destination.ValidateStorageOptions();
        CheckWritable(destination);
        string target = Path.GetFullPath(destination.DataSource);
        bool replace = string.Equals(target, Path.GetFullPath(source.DataSource),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (replace) CheckWritable(source);
        else if (repair != null && File.Exists(target))
            throw new SqlCeException(new SqlCeError(25114, -2147217897,
                $"File already exists. Try using a different database name. [ File name = {target} ]", [target, "", ""]));
        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        using var input = new FileStream(source.DataSource, FileMode.Open, FileAccess.Read, FileShare.None);
        if (input.Length > source.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
        byte[] bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        var old = new Sdf(bytes, source, upgrade, repair);
        byte[] image = shrink ? old.PackPages() : old.Rebuild(destination);
        if (image.Length > destination.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
        var validated = new Sdf(image, destination);
        if (repair != null) validated.VerifyRows();
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = File.GetUnixFileMode(input.Name);
        using var output = new FileStream(temp, options);
        try
        {
            output.Write(image);
            output.Flush(true);
            output.Dispose();
            if (replace)
            {
                input.Dispose();
                SqlCeConnection.ReplaceFile(temp, target, bytes, source.FileAccessRetryTimeout);
            }
            else File.Move(temp, target);
        }
        finally
        {
            output.Dispose();
            File.Delete(temp);
        }
    }

    public bool Verify() => Verify(VerifyOption.Default);

    public bool Verify(VerifyOption option)
    {
        if (!Enum.IsDefined(option)) throw new ArgumentOutOfRangeException(nameof(option));
        var options = Options();
        try
        {
            var database = new Sdf(File.ReadAllBytes(options.DataSource), options);
            if (option == VerifyOption.Enhanced) database.VerifyRows();
            return true;
        }
        catch (InvalidDataException) { return false; }
        catch (FileNotFoundException) { return false; }
        catch (SqlCeException e) when (e.NativeError == 25028) { return false; }
    }

    public void Dispose() => disposed = true;
}
