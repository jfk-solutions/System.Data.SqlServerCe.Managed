using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

public sealed class SqlCeConnection : DbConnection
{
    string connectionString = "";
    string path = "";
    SqlCeConnectionStringBuilder settings = new();
    string target = "";
    FileStream? file;
    Sdf? database;
    SqlCeTransaction? transaction;
    byte[]? pending;

    public SqlCeConnection() { }
    public SqlCeConnection(string? connectionString) => ConnectionString = connectionString;

    [AllowNull]
    public override string ConnectionString
    {
        get => connectionString;
        set
        {
            if (file != null) throw new InvalidOperationException("Connection already open.");
            var options = new SqlCeConnectionStringBuilder(value ?? "");
            options.ValidateStorageOptions();
            settings = options;
            path = options.DataSource;
            connectionString = value ?? "";
        }
    }

    public override string DataSource => path;
    public override string Database => path;
    public override int ConnectionTimeout => 0;
    public override string ServerVersion => "4.0.8876.1";
    public override ConnectionState State => file == null ? ConnectionState.Closed : ConnectionState.Open;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public new SqlCeCommand CreateCommand() => new("", this);
    protected override DbCommand CreateDbCommand() => CreateCommand();
    protected override DbProviderFactory DbProviderFactory => SqlCeProviderFactory.Instance;

    public override void Open()
    {
        if (file != null || path == "") throw new InvalidOperationException();
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            CheckSize(stream.Length);
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            database = new Sdf(bytes, settings);
            if (!settings.PersistSecurityInfo && settings.Password.Length != 0)
            {
                var visible = new SqlCeConnectionStringBuilder(connectionString);
                visible.Remove("Password");
                connectionString = visible.ConnectionString;
            }
            target = stream.Name;
            file = stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        OnStateChange(new(ConnectionState.Closed, ConnectionState.Open));
    }

    public override void Close()
    {
        if (file == null) return;
        transaction?.Rollback();
        file.Dispose();
        file = null;
        database = null;
        OnStateChange(new(ConnectionState.Open, ConnectionState.Closed));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Close();
        base.Dispose(disposing);
    }

    public new SqlCeTransaction BeginTransaction() => BeginTransaction(IsolationLevel.ReadCommitted);
    public new SqlCeTransaction BeginTransaction(IsolationLevel isolationLevel)
    {
        if (file == null || transaction != null) throw new InvalidOperationException();
        if (isolationLevel != IsolationLevel.ReadCommitted) throw new NotSupportedException();
        return transaction = new SqlCeTransaction(this);
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginTransaction(isolationLevel);

    internal Sdf Snapshot(SqlCeTransaction? tx, bool write)
    {
        if (database == null || transaction != tx) throw new InvalidOperationException("Check connection and transaction.");
        var bytes = pending ?? database.Image;
        if (write) return new Sdf((byte[])bytes.Clone(), settings);
        return pending == null ? database : new Sdf(bytes, settings);
    }

    void CheckSize(long length)
    {
        if (length > settings.MaxDatabaseSize * 1024L * 1024)
            throw new InvalidOperationException("Maximum database size exceeded.");
    }

    internal void Apply(Sdf next)
    {
        CheckSize(next.Image.Length);
        if (transaction == null) Publish(next);
        else pending = next.Image;
    }

    internal void Finish(SqlCeTransaction tx, bool commit)
    {
        if (transaction != tx) throw new InvalidOperationException();
        if (commit && pending != null) Publish(new Sdf(pending, settings));
        pending = null;
        transaction = null;
    }

    void Publish(Sdf next)
    {
        var original = file!;

        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = File.GetUnixFileMode(target);
        using (var replacement = new FileStream(temp, options))
        {
            try
            {
                replacement.Write(next.Image);
                replacement.Flush(true);
            }
            catch
            {
                replacement.Dispose();
                File.Delete(temp);
                throw;
            }
        }

        // Windows requires closing the target handle before replacing the file.
        original.Dispose();
        file = null;
        try
        {
            File.Move(temp, target, true);
            database = next;
        }
        finally
        {
            File.Delete(temp);
            file = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }
}

public enum CommitMode { Deferred = 0, Immediate = 1 }

public sealed class SqlCeTransaction : DbTransaction
{
    internal SqlCeTransaction(SqlCeConnection owner) => this.owner = owner;
    SqlCeConnection? owner;
    protected override DbConnection? DbConnection => owner;
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
    public override void Commit() => Finish(true);
    public void Commit(CommitMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Finish(true);
    }
    public override void Rollback() => Finish(false);
    void Finish(bool commit)
    {
        (owner ?? throw new InvalidOperationException()).Finish(this, commit);
        owner = null;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && owner != null) Rollback();
        base.Dispose(disposing);
    }
}

public sealed class SqlCeProviderFactory : DbProviderFactory
{
    public static readonly SqlCeProviderFactory Instance = new();
    private SqlCeProviderFactory() { }
    public override DbConnection CreateConnection() => new SqlCeConnection();
    public override DbDataAdapter CreateDataAdapter() => new SqlCeDataAdapter();
    public override DbCommand CreateCommand() => new SqlCeCommand();
    public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new SqlCeConnectionStringBuilder();
    public override DbParameter CreateParameter() => new SqlCeParameter();
}
