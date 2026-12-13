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

    public void CreateDatabase()
    {
        var options = Options();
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
