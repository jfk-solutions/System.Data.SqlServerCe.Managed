namespace System.Data.SqlServerCe;

public enum RdaBatchOption { BatchingOff, BatchingOn }
public enum RdaTrackOption { TrackingOff, TrackingOn, TrackingOnWithIndexes, TrackingOffWithIndexes }

public sealed class SqlCeRemoteDataAccess : IDisposable
{
    bool disposed;
    string? local;
    string? internetUrl;
    string? internetLogin;
    string? internetPassword;
    string? internetProxyServer;
    string? internetProxyLogin;
    string? internetProxyPassword;
    bool connectionManager;
    int connectTimeout;
    int sendTimeout;
    int receiveTimeout = 60000;
    short connectionRetryTimeout = 120;
    short compressionLevel = 1;

    public SqlCeRemoteDataAccess() { }

    public SqlCeRemoteDataAccess(string internetUrl, string localConnectionString)
    {
        InternetUrl = internetUrl;
        LocalConnectionString = localConnectionString;
    }

    public SqlCeRemoteDataAccess(string internetUrl, string internetLogin, string internetPassword,
        string localConnectionString) : this(internetUrl, localConnectionString)
    {
        InternetLogin = internetLogin;
        InternetPassword = internetPassword;
    }

    void Check()
    {
        if (disposed) throw new ObjectDisposedException(nameof(SqlCeRemoteDataAccess));
    }

    public string? LocalConnectionString
    {
        get { Check(); return local; }
        set
        {
            Check();
            local = new SqlCeConnectionStringBuilder(value ?? "").RemoteConnectionString();
        }
    }

    public string? InternetUrl
    {
        get { Check(); return internetUrl; }
        set { Check(); internetUrl = value; }
    }

    public string? InternetLogin
    {
        get { Check(); return internetLogin; }
        set { Check(); internetLogin = value; }
    }

    public string? InternetPassword
    {
        get { Check(); return internetPassword; }
        set { Check(); internetPassword = value; }
    }

    public string? InternetProxyServer
    {
        get { Check(); return internetProxyServer; }
        set { Check(); internetProxyServer = value; }
    }

    public string? InternetProxyLogin
    {
        get { Check(); return internetProxyLogin; }
        set { Check(); internetProxyLogin = value; }
    }

    public string? InternetProxyPassword
    {
        get { Check(); return internetProxyPassword; }
        set { Check(); internetProxyPassword = value; }
    }

    public bool ConnectionManager
    {
        get { Check(); return connectionManager; }
        set { Check(); connectionManager = value; }
    }

    public int ConnectTimeout
    {
        get { Check(); return connectTimeout; }
        set { Check(); connectTimeout = value; }
    }

    public int SendTimeout
    {
        get { Check(); return sendTimeout; }
        set { Check(); sendTimeout = value; }
    }

    public int ReceiveTimeout
    {
        get { Check(); return receiveTimeout; }
        set { Check(); receiveTimeout = value; }
    }

    public short ConnectionRetryTimeout
    {
        get { Check(); return connectionRetryTimeout; }
        set { Check(); connectionRetryTimeout = value; }
    }

    public short CompressionLevel
    {
        get { Check(); return compressionLevel; }
        set { Check(); compressionLevel = value; }
    }

    public void Pull(string localTableName, string sqlSelectString, string oleDBConnectionString) =>
        Pull(localTableName, sqlSelectString, oleDBConnectionString, RdaTrackOption.TrackingOff);

    public void Pull(string localTableName, string sqlSelectString, string oleDBConnectionString,
        RdaTrackOption trackOption) => Pull(localTableName, sqlSelectString, oleDBConnectionString, trackOption, null);

    public void Pull(string localTableName, string sqlSelectString, string oleDBConnectionString,
        RdaTrackOption trackOption, string? errorTable) => ValidateRequest(true);

    public void Push(string localTableName, string oleDBConnectionString) =>
        Push(localTableName, oleDBConnectionString, RdaBatchOption.BatchingOff);

    public void Push(string localTableName, string oleDBConnectionString, RdaBatchOption batchOption) =>
        ValidateRequest(true);

    public void SubmitSql(string sqlString, string oleDBConnectionString)
    {
        Check();
        if (string.IsNullOrEmpty(sqlString) || string.IsNullOrEmpty(oleDBConnectionString))
            throw new SqlCeException(InvalidArgument());
        ValidateRequest(false);
    }

    internal static SqlCeError InvalidArgument(string? option = null) =>
        new(option == null ? 28582 : 28644, -2147024809, option == null ? "" : $" [ {option} ]",
            [option ?? "", "", ""]) { Source = "Microsoft SQL Server Compact" };

    void ValidateRequest(bool requiresLocal)
    {
        Check();
        var errors = new List<SqlCeError>();
        if (requiresLocal && string.IsNullOrEmpty(local)) errors.Add(InvalidArgument("SubscriberConnectionString"));
        if (string.IsNullOrEmpty(internetUrl)) errors.Add(InvalidArgument("InternetURL"));
        void Range(string name, int value, int max, int code)
        {
            if (value >= 0 && value <= max) return;
            string option = "InetTransOpts." + name;
            var error = new SqlCeError(code, -2147024809, $" [ {value},{option} ]", [option, "", ""])
                { Source = "Microsoft SQL Server Compact" };
            error.NumericErrorParameters[0] = value;
            errors.Add(error);
        }
        Range(nameof(ConnectionRetryTimeout), connectionRetryTimeout, 900, 28644);
        Range(nameof(CompressionLevel), compressionLevel, 6, 28644);
        Range(nameof(ConnectTimeout), connectTimeout, 360000, 28645);
        Range(nameof(SendTimeout), sendTimeout, 360000, 28645);
        Range(nameof(ReceiveTimeout), receiveTimeout, 360000, 28645);
        if (errors.Count != 0)
        {
            errors.Add(InvalidArgument());
            throw new SqlCeException(new SqlCeErrorCollection(errors.ToArray()));
        }
        if (!requiresLocal && !Uri.TryCreate(internetUrl, UriKind.Absolute, out _))
            throw new SqlCeException(new SqlCeError(28033, -2147012890, $" [ {internetUrl} ]",
                [internetUrl!, "", ""]) { Source = "Microsoft SQL Server Compact" });

        throw new NotSupportedException("SQL Server Compact Remote Data Access server communication is not implemented.");
    }

    public void Dispose()
    {
        disposed = true;
        local = internetPassword = internetProxyPassword = null;
    }
}
