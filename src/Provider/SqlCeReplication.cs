namespace System.Data.SqlServerCe;

public enum AddOption { ExistingDatabase, CreateDatabase }
public enum DropOption { LeaveDatabase, DropDatabase, UnregisterSubscription }
public enum ExchangeType { None, Upload, BiDirectional = 3 }
public enum NetworkType { DefaultNetwork, TcpIpSockets, MultiProtocol }
public enum SecurityType { DBAuthentication, NTAuthentication }
public enum SnapshotTransferType { UNC, FTP }
public enum ValidateType { NoValidation, RowCountOnly }

public delegate void OnStartTableUpload(IAsyncResult ar, string tableName);
public delegate void OnStartTableDownload(IAsyncResult ar, string tableName);
public delegate void OnSynchronization(IAsyncResult ar, int percentComplete);

public sealed partial class SqlCeReplication : IDisposable
{
    volatile bool disposed;
    short cleanup;
    // The cleanup setter reports the last provider diagnostic. It does
    // not populate a fresh error collection when the value exceeds four.
    SqlCeErrorCollection diagnostics = new([]);

    public SqlCeReplication() { }

    public SqlCeReplication(string internetUrl, string internetLogin, string internetPassword,
        string publisher, string publisherDatabase, string publication, string subscriber,
        string subscriberConnectionString)
    {
        InternetUrl = internetUrl;
        InternetLogin = internetLogin;
        InternetPassword = internetPassword;
        Publisher = publisher;
        PublisherDatabase = publisherDatabase;
        PublisherSecurityMode = SecurityType.NTAuthentication;
        Publication = publication;
        Subscriber = subscriber;
        SubscriberConnectionString = subscriberConnectionString;
    }

    public SqlCeReplication(string internetUrl, string internetLogin, string internetPassword,
        string publisher, string publisherDatabase, string publisherLogin, string publisherPassword,
        string publication, string subscriber, string subscriberConnectionString)
        : this(internetUrl, internetLogin, internetPassword, publisher, publisherDatabase, publication,
            subscriber, subscriberConnectionString)
    {
        PublisherSecurityMode = SecurityType.DBAuthentication;
        PublisherLogin = publisherLogin;
        PublisherPassword = publisherPassword;
    }

    void Check()
    {
        if (disposed) throw new ObjectDisposedException(nameof(SqlCeReplication));
    }

    string? Limit(string? value, int maximum, bool sensitive = false)
    {
        if (value == null || value.Length <= maximum) return value;
        // Never echo passwords or a connection string into diagnostics.
        string display = sensitive ? "" : value;
        var error = new SqlCeError(28548, -2147024809, $" [ {value.Length},{maximum},{display} ]",
            [display, "", ""]) { Source = "Microsoft SQL Server Compact" };
        error.NumericErrorParameters[0] = value.Length;
        error.NumericErrorParameters[1] = maximum;
        diagnostics = new([error]);
        throw new SqlCeException(diagnostics);
    }

    public short PostSyncCleanup
    {
        get { Check(); return cleanup; }
        set
        {
            Check();
            if (value > 4) throw new SqlCeException(diagnostics);
            cleanup = value;
        }
    }

    public int PublisherChanges { get { Check(); return 0; } }
    public int PublisherConflicts { get { Check(); return 0; } }
    public int SubscriberChanges { get { Check(); return 0; } }
    public int SubscriberConflicts { get { Check(); return 0; } }

    string? distributor;
    string? distributorAddress;
    string? distributorLogin;
    string? distributorPassword;
    string? hostName;
    string? internetUrl;
    string? internetLogin;
    string? internetPassword;
    string? internetProxyServer;
    string? internetProxyLogin;
    string? internetProxyPassword;
    string? profileName = "DEFAULT";
    string? publisher;
    string? publisherAddress;
    string? publisherLogin;
    string? publisherPassword;
    string? publisherDatabase;
    string? publication;
    string? subscriber;
    string? subscriberConnectionString;
    short loginTimeout = 15;
    short queryTimeout = 300;
    short connectionRetryTimeout = 120;
    short compressionLevel = 1;
    int connectTimeout;
    int sendTimeout;
    int receiveTimeout = 60000;
    bool connectionManager;
    NetworkType distributorNetwork;
    NetworkType publisherNetwork;
    SecurityType distributorSecurityMode;
    SecurityType publisherSecurityMode;
    ExchangeType exchangeType = ExchangeType.BiDirectional;
    ValidateType validate;
    SnapshotTransferType snapshotTransferType = (SnapshotTransferType)99;

    public string? Distributor
    {
        get { Check(); return distributor; }
        set { Check(); distributor = Limit(value, 128); }
    }

    public string? DistributorAddress
    {
        get { Check(); return distributorAddress; }
        set { Check(); distributorAddress = Limit(value, 128); }
    }

    public string? DistributorLogin
    {
        get { Check(); return distributorLogin; }
        set { Check(); distributorLogin = Limit(value, 128); }
    }

    public string? DistributorPassword
    {
        get { Check(); return distributorPassword; }
        set { Check(); distributorPassword = Limit(value, 128, sensitive: true); }
    }

    public string? HostName
    {
        get { Check(); return hostName; }
        set { Check(); hostName = Limit(value, 128); }
    }

    public string? InternetUrl
    {
        get { Check(); return internetUrl; }
        set { Check(); internetUrl = Limit(value, 255); }
    }

    public string? InternetLogin
    {
        get { Check(); return internetLogin; }
        set { Check(); internetLogin = Limit(value, 255); }
    }

    public string? InternetPassword
    {
        get { Check(); return internetPassword; }
        set { Check(); internetPassword = Limit(value, 255, sensitive: true); }
    }

    public string? InternetProxyServer
    {
        get { Check(); return internetProxyServer; }
        set { Check(); internetProxyServer = Limit(value, 255); }
    }

    public string? InternetProxyLogin
    {
        get { Check(); return internetProxyLogin; }
        set { Check(); internetProxyLogin = Limit(value, 255); }
    }

    public string? InternetProxyPassword
    {
        get { Check(); return internetProxyPassword; }
        set { Check(); internetProxyPassword = Limit(value, 255, sensitive: true); }
    }

    public string? ProfileName
    {
        get { Check(); return profileName; }
        set { Check(); profileName = Limit(value, 127); }
    }

    public string? Publisher
    {
        get { Check(); return publisher; }
        set { Check(); publisher = Limit(value, 128); }
    }

    public string? PublisherAddress
    {
        get { Check(); return publisherAddress; }
        set { Check(); publisherAddress = Limit(value, 128); }
    }

    public string? PublisherLogin
    {
        get { Check(); return publisherLogin; }
        set { Check(); publisherLogin = Limit(value, 128); }
    }

    public string? PublisherPassword
    {
        get { Check(); return publisherPassword; }
        set { Check(); publisherPassword = Limit(value, 128, sensitive: true); }
    }

    public string? PublisherDatabase
    {
        get { Check(); return publisherDatabase; }
        set { Check(); publisherDatabase = Limit(value, 128); }
    }

    public string? Publication
    {
        get { Check(); return publication; }
        set { Check(); publication = Limit(value, 128); }
    }

    public string? Subscriber
    {
        get { Check(); return subscriber; }
        set { Check(); subscriber = Limit(value, 128); }
    }

    public string? SubscriberConnectionString
    {
        get { Check(); return subscriberConnectionString; }
        set
        {
            Check();
            var options = new SqlCeConnectionStringBuilder(value ?? "");
            subscriberConnectionString = Limit(options.RemoteConnectionString(), 512, sensitive: true);
        }
    }

    public short LoginTimeout
    {
        get { Check(); return loginTimeout; }
        set { Check(); loginTimeout = value; }
    }

    public short QueryTimeout
    {
        get { Check(); return queryTimeout; }
        set { Check(); queryTimeout = value; }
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

    public bool ConnectionManager
    {
        get { Check(); return connectionManager; }
        set { Check(); connectionManager = value; }
    }

    public NetworkType DistributorNetwork
    {
        get { Check(); return distributorNetwork; }
        set { Check(); distributorNetwork = (NetworkType)unchecked((ushort)value); }
    }

    public NetworkType PublisherNetwork
    {
        get { Check(); return publisherNetwork; }
        set { Check(); publisherNetwork = (NetworkType)unchecked((ushort)value); }
    }

    public SecurityType DistributorSecurityMode
    {
        get { Check(); return distributorSecurityMode; }
        set { Check(); distributorSecurityMode = (SecurityType)unchecked((ushort)value); }
    }

    public SecurityType PublisherSecurityMode
    {
        get { Check(); return publisherSecurityMode; }
        set { Check(); publisherSecurityMode = (SecurityType)unchecked((ushort)value); }
    }

    public ExchangeType ExchangeType
    {
        get { Check(); return exchangeType; }
        set { Check(); exchangeType = (ExchangeType)unchecked((ushort)value); }
    }

    public ValidateType Validate
    {
        get { Check(); return validate; }
        set { Check(); validate = (ValidateType)unchecked((ushort)value); }
    }

    public SnapshotTransferType SnapshotTransferType
    {
        get { Check(); return snapshotTransferType; }
        set { Check(); snapshotTransferType = value; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            CancelSynchronize();
            disposed = true;
            distributorPassword = publisherPassword = internetPassword = internetProxyPassword = subscriberConnectionString = null;
        }
    }
}
