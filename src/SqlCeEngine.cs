using System.Globalization;

namespace System.Data.SqlServerCe;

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

    public void Upgrade(string destinationConnectionString)
    {
        var source = Options();
        bool replace = string.IsNullOrEmpty(destinationConnectionString);
        var destination = replace ? source : new SqlCeConnectionStringBuilder(destinationConnectionString);
        destination.ValidateStorageOptions();
        CheckWritable(destination);
        string target = Path.GetFullPath(destination.DataSource);
        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        using var input = new FileStream(source.DataSource, FileMode.Open, FileAccess.Read, FileShare.None);
        if (input.Length > source.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
        byte[] bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        var old = new Sdf(bytes, source, upgrade: true);
        byte[] image = old.Rebuild(destination);
        if (image.Length > destination.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
        _ = new Sdf(image, destination);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = File.GetUnixFileMode(input.Name);
        using var output = new FileStream(temp, options);
        try
        {
            output.Write(image);
            output.Flush(true);
            output.Dispose();
            if (replace) input.Dispose();
            File.Move(temp, target, replace);
        }
        finally
        {
            output.Dispose();
            File.Delete(temp);
        }
    }

    public bool Verify()
    {
        var options = Options();
        try
        {
            _ = new Sdf(File.ReadAllBytes(options.DataSource), options);
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    public void Dispose() => disposed = true;
}
