using System.Data;
using System.Data.SqlServerCe;

static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
}

if (args is ["--temp-limit"])
{
    TempFileLimitTests.Run();
    return;
}

if (args is ["--locks"])
{
    LockHintTests.Run();
    LockEscalationTests.Run();
    ParallelUpdateTests.Run();
    IsolationTests.Run();
    return;
}

if (args is ["--auto-shrink", var shrinkSource, var shrinkResult])
{
    AutoShrinkTests.Boundaries(shrinkSource);
    AutoShrinkTests.Run(shrinkResult);
    return;
}

if (args is ["--case-sensitive", var casePath])
{
    CaseSensitiveTests.Create("Data Source=" + casePath);
    CaseSensitiveTests.Compact("Data Source=" + casePath);
    return;
}

if (args is ["--sample-write", var originalSample, var sampleCopy])
{
    Console.WriteLine(PublicSample.WriteCopy(originalSample, sampleCopy));
    return;
}

if (args is ["--sample", var sample])
{
    Console.WriteLine(PublicSample.Scan(sample));
    return;
}

if (args is ["--schema", var schemaFile])
{
    SchemaMetadataTests.Compare(schemaFile);
    return;
}

if (args is ["--numeric", var numericReference])
{
    NumericComparison.Run(numericReference, false);
    return;
}

if (args is ["--windows"])
{
    WindowTests.Run(null);
    return;
}

if (args is ["--bookmarks"])
{
    SharedFileTests.Run();
    return;
}

if (args is ["--readers"])
{
    ReaderStateTests.Run();
    return;
}

if (args is ["--hyphens"])
{
    HyphenOrderTests.Run();
    return;
}

if (args is ["--file-access"])
{
    FileAccessTests.Run();
    return;
}

if (args is ["--publication"])
{
    PublicationTests.Run();
    return;
}

if (args is ["--publication-worker", var workerPath, var interval])
{
    PublicationTests.Worker(workerPath, int.Parse(interval));
    return;
}

if (args is ["--large-address", var largePath])
{
    LargeAddressTests.Run(largePath);
    return;
}

if (args is ["--image-boundary", var imageFile, var action])
{
    ImageBoundary.Run(imageFile, action);
    return;
}

if (args is ["--large-write"])
{
    LargeWriteTests.Run();
    return;
}

if (args is ["--shadow-worker", var shadowPath, var encryption, var phase])
{
    ShadowCommitTests.Worker(shadowPath, int.Parse(encryption), phase);
    return;
}

if (args is ["--shadow"])
{
    ShadowCommitTests.Run(null);
    return;
}

Contract.Compare(args is ["--contract"]);
ApiMetadata.Compare(Path.Combine(AppContext.BaseDirectory, "SqlCe4.metadata"));
if (args is ["--contract"]) return;

ChecksumTests.Run();
CatalogWeightTests.Run();
if (args is ["--checksum"]) return;
if (args is not ["--after-native", _]) ExtentCacheTests.Run();
if (args is ["--cache"]) return;
HeapReaderTests.Run();
IndexAggregateTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"));
DdlTransactionTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"));
UnionTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"), extensions: true);
CommandPreparationTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"));
Contract.CheckTransactionError();
LargeValueTests.ReadNative();
LargeParameterTests.Verify(true, 0);
LargeParameterTests.Verify(false, 0);
SliceFilterTests.Run();
ParameterTests.Run();
BatchKeyTests.Run();
ConnectionOptionTests.Run();
FileAccessTests.Run();
if (args is not ["--after-native", _])
{
    TempFileLimitTests.Run();
    LargeWriteTests.Run(args.Length == 0 ? null : args[0]);
    WindowTests.Run(args.Length == 0 ? null : args[0] + ".windows.sdf");
    string versions = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".rv.sdf";
    try
    {
        RowVersionTests.Create(versions);
        if (args.Length == 0) RowVersionTests.Change(versions);
    }
    finally { if (args.Length == 0) File.Delete(versions); }
    BuilderTests.Run();
    SchemaMetadataTests.Run();
    HyphenOrderTests.Run();
    FlushIntervalTests.Run(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"));
    PublicationTests.Run();
    ShadowCommitTests.Run(args.Length == 0 ? null : args[0]);
    string shrinkFile = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") :
        args[0] + ".shrink-managed.sdf";
    try { AutoShrinkTests.Run(shrinkFile); }
    finally { if (args.Length == 0) File.Delete(shrinkFile); }
    IndexAllocationTests.Run();
    AppendRowTests.Run();
    foreach (bool encrypted in new[] { false, true })
    {
        SnapshotSortTests.Run(encrypted);
        string deletePath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") :
            args[0] + (encrypted ? ".deletes-encrypted.sdf" : ".deletes.sdf");
        try { PointDeleteTests.Run(deletePath, encrypted); }
        finally { if (args.Length == 0) File.Delete(deletePath); }
        string updatePath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") :
            args[0] + (encrypted ? ".updates-encrypted.sdf" : ".updates.sdf");
        try { PointWriteTests.Run(updatePath, encrypted); }
        finally { if (args.Length == 0) File.Delete(updatePath); }
    }
}
ReaderStateTests.Run();
DataDirectoryTests.Run();
RemoteAccessTests.Run();
ReplicationTests.Run();
CheckUnavailableReplication();
SharedFileTests.Run();
TransactionCursorTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"));
NullRangeTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"));
CursorRefreshTests.Run(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf"));
IsolationTests.Run();
LockHintTests.Run();
LockEscalationTests.Run();
ParallelUpdateTests.Run(args.Length == 1 ? args[0] + ".parallel.sdf" : "");
EnlistmentTests.Run().GetAwaiter().GetResult();

var builder = new SqlCeConnectionStringBuilder("DataSource='a;b';LCID=1033;Encrypt=false");
Check(builder.DataSource == "a;b" && builder.InitialLcid == 1033 && !builder.Encrypt, "Connection aliases.");
Check(builder.ContainsKey("Pwd") && !builder.ShouldSerialize("Password") &&
    builder.MaxDatabaseSize == 256 && builder.Enlist && builder.Count == 3, "Connection defaults.");
builder.Remove("Initial LCID");
builder.Password = "p;ass";
var parsed = new SqlCeConnectionStringBuilder(builder.ConnectionString);
Check(parsed.Password == "p;ass" && parsed.DataSource == "a;b" && parsed.InitialLcid == -1, "Option round trip.");
try { using var invalid = new SqlCeConnection("Encrypt=true"); throw new Exception("Missing password accepted."); }
catch (ArgumentException) { }
builder.Clear();
Check(builder.ConnectionString == "" && builder.Count == 0, "Connection reset.");

if (args is ["--after-native", var nativePath])
{
    ManagedIndexTests.AfterNative(nativePath + ".windows.sdf");
    ComputedColumnTests.AfterNative(nativePath + ".windows.sdf");
    CheckConstraintTests.AfterNative(nativePath + ".windows.sdf");
    AutoShrinkTests.Boundaries(nativePath + ".shrink-native.sdf");
    ShadowCommitTests.CheckNative(nativePath);
    RowVersionTests.Change(nativePath + ".rv-native.sdf");
    NumericComparison.Run(nativePath + ".numeric.txt", false);
    ApiMetadata.Compare(nativePath + ".api.txt");
    BuilderTests.Compare(nativePath + ".builder.txt");
    SchemaMetadataTests.Compare(nativePath + ".schema.txt");
    UnionTests.CompareTypes(nativePath + ".union.txt", false);
    EncryptionModeTests.Verify(nativePath + ".engine.sdf");
    EncryptionModeTests.Change(nativePath + ".engine-native.sdf");
    EncryptionModeTests.Verify(nativePath + ".engine-native.sdf");
    PageComparison.Check(nativePath + ".pages.sdf", false);
    PageComparison.Check(nativePath + ".pages-encrypted.sdf", true);
    PageComparison.Check(nativePath + ".pages-engine.sdf", true, true);
    PageComparison.CheckMaps(nativePath + ".maps.sdf", false);
    PageComparison.CheckMaps(nativePath + ".maps-encrypted.sdf", true);
    PageComparison.CheckMaps(nativePath + ".maps-engine.sdf", true);
    IndexedUpdateTests.CheckRows(nativePath + ".deletes.sdf", false, false, true);
    IndexedUpdateTests.CheckRows(nativePath + ".deletes-encrypted.sdf", true, false, true);
    IndexedUpdateTests.Check(nativePath + ".updates.sdf", false, true);
    IndexedUpdateTests.Check(nativePath + ".updates-encrypted.sdf", true, true);
    LongKeyTests.Check(nativePath + ".long-native.sdf");
    DeepIndexTests.Collapse(nativePath + ".deep.sdf");
    DeepIndexTests.Change(nativePath + ".deep-native.sdf");
    CatalogPrefixTests.Verify(nativePath + ".prefix.sdf");
    ScaledPredicateTests.Verify(nativePath + ".scaled-native");
    StatisticsLayout.Compare(nativePath + ".hist-managed.sdf", nativePath + ".hist-native.sdf");
    StatisticsLayout.CheckDrop(nativePath + ".hist-native.sdf");
    StatisticsLayout.CheckDrop(nativePath + ".hist-managed.sdf");
    AlterColumnTests.Verify(nativePath + ".alter-ms.sdf");
    AlterColumnTests.Verify(nativePath + ".alter-native.sdf");
    AlterColumnTests.Change(nativePath + ".alter-managed.sdf");
    AlterColumnTests.Verify(nativePath + ".alter-managed.sdf");
    DropColumnTests.Verify(nativePath + ".drop-ms.sdf");
    DropColumnTests.Verify(nativePath + ".drop-native.sdf");
    DropColumnTests.Change(nativePath + ".drop-managed.sdf");
    DropColumnTests.Verify(nativePath + ".drop-managed.sdf");
    AlterConstraintTests.Verify(nativePath + ".keys.sdf");
    AlterConstraintTests.Compact(nativePath + ".keys-native.sdf");
    AlterConstraintTests.Change(nativePath + ".keys-native.sdf");
    AlterConstraintTests.Verify(nativePath + ".keys-native.sdf");
    InsertSelectTests.Verify(nativePath + ".copy-native.sdf");
    ReferenceActionTests.Exercise(nativePath + ".refs.sdf", 3);
    ReferenceActionTests.Exercise(nativePath + ".native-refs.sdf", 2);
    CaseSensitiveTests.Verify("Data Source=" + nativePath + ".case-managed.sdf");
    CaseSensitiveTests.Compact("Data Source=" + nativePath + ".case-native.sdf");
    foreach (int locale in TypedIndexTests.Locales)
    {
        string connection = "Data Source=" + nativePath + ".native-" + locale + ".sdf";
        using var verifier = new SqlCeEngine(connection);
        Check(verifier.Verify(VerifyOption.Enhanced), "Native keys for " + locale);
        TypedIndexTests.CheckLocalized(connection, locale);
    }
    TypedIndexTests.CheckUpgrade("Data Source=" + nativePath + ".greek.sdf", 2, false);
    var localized = "Data Source=" + nativePath + ".localized.sdf";
    TypedIndexTests.CheckLocalized(localized);
    using (var engine = new SqlCeEngine(localized)) engine.Compact(null);
    TypedIndexTests.CheckLocalized(localized);
    var typedCs = "Data Source=" + nativePath + ".typed-native.sdf";
    TypedIndexTests.Check(typedCs);
    using (var typed = new SqlCeEngine(typedCs)) typed.Compact(null);
    TypedIndexTests.Check(typedCs);
    TrackingTests.CheckUpgrade("Data Source=" + nativePath + ".tracking-upgrade-native.sdf");
    TrackingTests.CheckSchema("Data Source=" + nativePath + ".tracking-altered-native.sdf");
    TrackingTests.CheckTracked("Data Source=" + nativePath + ".tracking.sdf");
    TrackingTests.Write("Data Source=" + nativePath + ".tracking.sdf");
    TrackingTests.VerifyChanges("Data Source=" + nativePath + ".tracking.sdf");
    TrackingTests.Compact("Data Source=" + nativePath + ".tracking-native.sdf");
    TrackingTests.VerifyChanges("Data Source=" + nativePath + ".tracking-native.sdf");
    LargeValueTests.AfterNative(nativePath);
    LargeParameterTests.CheckCursorUpdates(nativePath + ".cursor-updates.sdf");
    using (var repaired = new SqlCeConnection("Data Source=" + nativePath + ".repair.sdf;Password=RoundTrip123"))
    {
        repaired.Open();
        using var probe = new SqlCeCommand("SELECT COUNT(*) FROM Samples WHERE Id=3", repaired);
        Check(probe.ExecuteScalar() is 1, "Native insert after repair.");
    }
    using (var copy = new SqlCeConnection("Data Source=" + nativePath + ".schema.sdf.compact.sdf;Password=RoundTrip123"))
    {
        copy.Open();
        using var insert = new SqlCeCommand("INSERT INTO Tickets(Payload) VALUES(50)", copy);
        insert.ExecuteNonQuery();
        insert.CommandText = "SELECT @@IDENTITY";
        Check(insert.ExecuteScalar() is 29m, "Identity after native insert.");
        insert.CommandText = "INSERT INTO Settings(Id) VALUES(5)";
        insert.ExecuteNonQuery();
        insert.CommandText = "SELECT NativeValue FROM Settings WHERE Id=5";
        Check(insert.ExecuteScalar() is 19, "Default added by native provider.");
    }
    using var upgraded = new SqlCeConnection("Data Source=" + nativePath + ".upgrade.sdf");
    upgraded.Open();
    using var migrated = new SqlCeCommand("SELECT COUNT(*) FROM Entries", upgraded);
    Check((int)migrated.ExecuteScalar()! == 0, "Native cascade after migration.");
    foreach (string suffix in new[] { ".secure.sdf", ".newsecure.sdf" })
    {
        using var secureDb = new SqlCeConnection("Data Source=" + nativePath + suffix + ";Password=RoundTrip123");
        secureDb.Open();
        using var verify = new SqlCeCommand("SELECT Qty FROM Items WHERE Id = 77", secureDb);
        Check((int)verify.ExecuteScalar()! == 55, "Native encrypted update.");
    }
    using var reopened = new SqlCeConnection("Data Source=" + nativePath);
    reopened.Open();
    using var query = new SqlCeCommand("SELECT COUNT(*) FROM Items", reopened);
    Check((int)query.ExecuteScalar()! == 3, "Row count after native insert.");
    query.CommandText = "SELECT Name, Qty, Extra FROM Items WHERE Id = 99";
    using var result = query.ExecuteReader();
    Check(result.Read() && result.GetString(0) == "native" && result.GetInt32(1) == 5 &&
        result.IsDBNull(2) && !result.Read(), "Native insert was not visible.");
    using var createdConnection = new SqlCeConnection("Data Source=" + nativePath + ".empty.sdf");
    createdConnection.Open();
    using var checkDdl = new SqlCeCommand("SELECT Label FROM Created WHERE Id = 17", createdConnection);
    Check((string)checkDdl.ExecuteScalar()! == "native", "Native DDL on managed database failed.");
    using var growth = new SqlCeConnection("Data Source=" + nativePath + ".growth.sdf");
    growth.Open();
    using var countRows = new SqlCeCommand("SELECT COUNT(*) FROM Items", growth);
    Check((int)countRows.ExecuteScalar()! == 1103, "Native insert after heap growth.");
    using var schemaDb = new SqlCeConnection("Data Source=" + nativePath + ".schema.sdf");
    schemaDb.Open();
    using var schemaQuery = new SqlCeCommand("SELECT Title FROM Products WHERE Id = 2", schemaDb);
    Check((string)schemaQuery.ExecuteScalar()! == "native", "Native write to managed table.");
    schemaQuery.CommandText = "SELECT Later FROM Batch0 WHERE Id = 0";
    Check((string)schemaQuery.ExecuteScalar()! == "native", "Native update of appended column.");
    schemaQuery.CommandText = "SELECT COUNT(*) FROM [Order Details]";
    Check((int)schemaQuery.ExecuteScalar()! == 0, "Native cascade persisted.");
    schemaQuery.CommandText = "SELECT KeyId FROM NativeExtension";
    Check((int)schemaQuery.ExecuteScalar()! == 12345, "Native extension of managed catalog.");
    schemaQuery.CommandText = "DROP INDEX Ranks.IX_Native";
    schemaQuery.ExecuteNonQuery();
    schemaQuery.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME = 'Ranks'";
    Check((int)schemaQuery.ExecuteScalar()! == 4, "Drop native standalone index.");
    Console.WriteLine("Managed reopen after native DDL and DML passed.");
    return;
}

foreach (string password in new[] { "", ";Password=CaseTest12" })
{
    string file = args.Length == 0 || password.Length != 0
        ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".case-managed.sdf";
    try
    {
        string cs = "Data Source=" + file + password;
        CaseSensitiveTests.Create(cs);
        CaseSensitiveTests.Compact(cs);
    }
    finally { if (args.Length == 0 || password.Length != 0) File.Delete(file); }
}

foreach (int locale in TypedIndexTests.Locales)
{
    string file = (args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()) : args[0]) +
        ".managed-" + locale + ".sdf";
    try
    {
        string connection = "Data Source=" + file;
        TypedIndexTests.CreateLocalized(connection, locale);
        TypedIndexTests.CheckLocalized(connection, locale);
        using var verifier = new SqlCeEngine(connection);
        Check(verifier.Verify(VerifyOption.Enhanced), "Managed keys for " + locale);
    }
    finally { if (args.Length == 0) File.Delete(file); }
}
string latinFile = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".latin.sdf";
try
{
    var cs = "Data Source=" + latinFile;
    TypedIndexTests.CreateLocalized(cs, 1031);
    TypedIndexTests.CheckLocalized(cs);
    using var engine = new SqlCeEngine(cs);
    Check(engine.Verify(VerifyOption.Enhanced), "Localized keys after update.");
}
finally { if (args.Length == 0) File.Delete(latinFile); }

string typedFile = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".typed-managed.sdf";
try
{
    var cs = "Data Source=" + typedFile;
    TypedIndexTests.Create(cs);
    TypedIndexTests.Check(cs);
}
finally { if (args.Length == 0) File.Delete(typedFile); }

string trackingUpgrade = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".tracking-upgrade.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LegacyTracking.sdf"), trackingUpgrade);
try
{
    var cs = "Data Source=" + trackingUpgrade;
    TrackingTests.Upgrade(cs);
    if (args.Length == 0) TrackingTests.CheckUpgrade(cs);
}
finally { if (args.Length == 0) File.Delete(trackingUpgrade); }

string trackingFile = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".tracking-managed.sdf";
try
{
    var cs = "Data Source=" + trackingFile;
    TrackingTests.Create(cs);
    TrackingTests.CheckTracked(cs);
    TrackingTests.Write(cs);
    TrackingTests.Compact(cs);
    if (args.Length == 0) TrackingTests.VerifyChanges(cs);
}
finally { if (args.Length == 0) File.Delete(trackingFile); }

string alteredFile = trackingFile + ".altered.sdf";
try
{
    var cs = "Data Source=" + alteredFile;
    TrackingTests.ChangeSchema(cs);
    if (args.Length == 0) TrackingTests.CheckSchema(cs);
}
finally { if (args.Length == 0) File.Delete(alteredFile); }

string references = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".refs.sdf";
try
{
    ReferenceActionTests.Create(references);
    ReferenceActionTests.Exercise(references, 1);
    using var engine = new SqlCeEngine("Data Source=" + references);
    engine.Compact(null);
    if (args.Length == 0) ReferenceActionTests.Exercise(references, 2);
}
finally { if (args.Length == 0) File.Delete(references); }

string longPath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".long.sdf";
try { LongKeyTests.Create(longPath); }
finally { if (args.Length == 0) File.Delete(longPath); }

string deepPath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".deep.sdf";
try
{
    DeepIndexTests.Create(deepPath);
    if (args.Length == 0)
    {
        DeepIndexTests.Change(deepPath);
        DeepIndexTests.Collapse(deepPath);
    }
}
finally { if (args.Length == 0) File.Delete(deepPath); }

string prefixPath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".prefix.sdf";
try { CatalogPrefixTests.Create(prefixPath); }
finally { if (args.Length == 0) File.Delete(prefixPath); }

string enginePath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".engine.sdf";
try
{
    EncryptionModeTests.Create(enginePath);
    if (args.Length != 0) File.Copy(enginePath, args[0] + ".engine-managed.sdf");
    else
    {
        EncryptionModeTests.Change(enginePath);
        EncryptionModeTests.Verify(enginePath);
    }
}
finally
{
    if (args.Length == 0)
    {
        File.Delete(enginePath);
        File.Delete(enginePath + ".copy");
    }
}

ParameterWriteMatrix.Verify(Path.Combine(AppContext.BaseDirectory, "SqlCe4.parameter-writes"));
ParameterWriteMatrix.VerifyWidths(Path.Combine(AppContext.BaseDirectory, "SqlCe4.width-writes"));
ParameterWriteMatrix.VerifyWide(Path.Combine(AppContext.BaseDirectory, "SqlCe4.wide-writes"));
ParameterWriteMatrix.VerifyTyped(Path.Combine(AppContext.BaseDirectory, "SqlCe4.typed-writes"), false);
ParameterWriteMatrix.VerifyTyped(Path.Combine(AppContext.BaseDirectory, "SqlCe4.date-guid-writes"), true);
TextConversionMatrix.Verify(Path.Combine(AppContext.BaseDirectory, "SqlCe4.money"), false);
TextConversionMatrix.VerifyVariableMoney(Path.Combine(AppContext.BaseDirectory, "SqlCe4.money"));
TextConversionMatrix.Verify(Path.Combine(AppContext.BaseDirectory, "SqlCe4.integers"), true);
TextConversionMatrix.VerifyFloating(Path.Combine(AppContext.BaseDirectory, "SqlCe4.floating"), true);
TextConversionMatrix.VerifyNumerics(Path.Combine(AppContext.BaseDirectory, "SqlCe4.numeric-text"), true);
TextConversionMatrix.VerifyDates(Path.Combine(AppContext.BaseDirectory, "SqlCe4.dates"));
DateConversionMatrix.Verify(Path.Combine(AppContext.BaseDirectory, "SqlCe4.dates"));
AlterConversionMatrix.Verify(Path.Combine(AppContext.BaseDirectory, "SqlCe4.alter"), true);
if (args.Length != 0) ScaledPredicateTests.Create(args[0] + ".scaled-managed");
string refreshPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
try { StatisticsLayout.CheckRefresh(refreshPath); }
finally { File.Delete(refreshPath); }
if (args.Length != 0)
{
    string histogramPath = args[0] + ".hist-managed.sdf";
    IntegerStatisticsTests.Create(histogramPath);
    StatisticsLayout.Read(histogramPath);
}
else
{
    string statsPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
    try
    {
        IntegerStatisticsTests.Create(statsPath);
        StatisticsLayout.CheckDrop(statsPath);
    }
    finally { File.Delete(statsPath); }
}
string alterPath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".alter.sdf";
try
{
    AlterColumnTests.Create(alterPath);
    if (args.Length != 0) File.Copy(alterPath, args[0] + ".alter-ms.sdf");
    AlterColumnTests.Change(alterPath);
    if (args.Length == 0) AlterColumnTests.Verify(alterPath);
}
finally { if (args.Length == 0) File.Delete(alterPath); }

string dropPath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".drop.sdf";
try
{
    DropColumnTests.Create(dropPath);
    if (args.Length != 0) File.Copy(dropPath, args[0] + ".drop-ms.sdf");
    DropColumnTests.Change(dropPath);
    if (args.Length == 0) DropColumnTests.Verify(dropPath);
}
finally { if (args.Length == 0) File.Delete(dropPath); }

string keyPath = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".keys.sdf";
try
{
    AlterConstraintTests.Create(keyPath);
    AlterConstraintTests.Compact(keyPath);
    if (args.Length == 0)
    {
        AlterConstraintTests.Change(keyPath);
        AlterConstraintTests.Verify(keyPath);
    }
}
finally { if (args.Length == 0) File.Delete(keyPath); }

string copied = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".copy.sdf";
try { InsertSelectTests.Create(copied); }
finally { if (args.Length == 0) File.Delete(copied); }

string greek = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".greek.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LegacyGreek.sdf"), greek);
try
{
    using var engine = new SqlCeEngine("Data Source=" + greek);
    engine.Upgrade();
    Check(BitConverter.ToInt32(File.ReadAllBytes(greek), 40) == 1032, "Upgrade lost locale.");
    TypedIndexTests.CheckUpgrade(engine.LocalConnectionString, 1, false);
}
finally { if (args.Length == 0) File.Delete(greek); }

string generated = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".generated.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LegacyGenerated.sdf"), generated);
try
{
    var before = File.ReadAllBytes(generated);
    using var engine = new SqlCeEngine("Data Source=" + generated);
    try { engine.Upgrade("LCID=9999"); throw new Exception("Invalid destination locale accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25033 && e.Errors[0].NumericErrorParameters[0] == 9999) { }
    Check(before.SequenceEqual(File.ReadAllBytes(generated)), "Failed upgrade changed source.");
    engine.Upgrade();
    PredicateTests.Run(engine.LocalConnectionString);
    AggregateTests.Run(engine.LocalConnectionString);
    PagingTests.Run(engine.LocalConnectionString);
    ScalarTests.Run(engine.LocalConnectionString);
    WideWriteTests.Run(engine.LocalConnectionString);
    FloatingMoneyWriteTests.Run(engine.LocalConnectionString);
    MoneyColumnWriteTests.Run(engine.LocalConnectionString);
    MoneyFloatingTests.Run(engine.LocalConnectionString);
    FloatingMoneyParameterTests.Run(engine.LocalConnectionString);
    WideNumericArgumentTests.Run(engine.LocalConnectionString, Path.Combine(AppContext.BaseDirectory, "SqlCe4.numeric-float"));
    ExtendedScalarTests.Run();
    ValuesSourceTests.Run();
    TopTiesTests.Run();
    MergeTests.Run();
    JsonTests.Run(engine.LocalConnectionString);
    DateSplitTests.Run();
    MoreWindowTests.Run();
    TriggerExtensionTests.Run();
    CheckConstraintTests.Run();
    ComputedColumnTests.Run();
    ManagedIndexTests.Run();
    TemporaryTableTests.Run();
    ExplainTests.Run(engine.LocalConnectionString);
    ExtendedAggregateTests.Run();
    TryConversionTests.Run(engine.LocalConnectionString);
    ArithmeticTests.Run(engine.LocalConnectionString);
    TrackingTests.CheckPlain(engine.LocalConnectionString);
    using var db = new SqlCeConnection(engine.LocalConnectionString);
    db.Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO Sample(Flag) VALUES(DEFAULT)";
    cmd.ExecuteNonQuery();
    cmd.CommandText = "SELECT Id, Flag, N FROM Sample";
    using var reader = cmd.ExecuteReader();
    Check(reader.Read() && reader.GetInt32(0) == 1 && reader.GetBoolean(1) && reader.GetString(2) == "test",
        "Upgrade lost generated values.");
}
finally { if (args.Length == 0) File.Delete(generated); }

string compressed = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Compressed.sdf"), compressed);
try
{
    using var db = new SqlCeConnection("Data Source=" + compressed);
    db.Open();
    using var cmd = new SqlCeCommand("CREATE TABLE Scratch (Id int)", db);
    cmd.ExecuteNonQuery();
    cmd.CommandText = "DROP TABLE Scratch";
    cmd.ExecuteNonQuery();
    db.Close();
    db.Open();
    cmd.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS";
    Check((int)cmd.ExecuteScalar()! == 25, "Two-byte catalog prefixes.");
}
finally { File.Delete(compressed); }

string legacy = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".upgrade.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Legacy.sdf"), legacy);
try
{
    var original = File.ReadAllBytes(legacy);
    using var old = new SqlCeConnection("Data Source=" + legacy);
    try { old.Open(); throw new Exception("Legacy database opened without migration."); }
    catch (SqlCeInvalidDatabaseFormatException e) when (e.NativeError == 25138) { }
    using var engine = new SqlCeEngine(old.ConnectionString);
    string encrypted = "Data Source=" + legacy + ".copy;Password=RoundTrip123";
    engine.Upgrade(encrypted);
    try
    {
        using var copy = new SqlCeConnection(encrypted);
        copy.Open();
        using var query = new SqlCeCommand("SELECT Title FROM Groups WHERE Id = 42", copy);
        Check((string)query.ExecuteScalar()! == "first", "Encrypted upgrade destination.");
        Check(original.SequenceEqual(File.ReadAllBytes(legacy)), "Upgrade changed source.");
    }
    finally { File.Delete(legacy + ".copy"); }
    engine.Upgrade();
    Check(engine.Verify(), "Upgrade verification.");
    try { engine.Upgrade(); throw new Exception("Repeated upgrade accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25169) { }
    old.Open();
    using var cmd = new SqlCeCommand("SELECT Active FROM Entries WHERE GroupId = 42", old);
    Check((bool)cmd.ExecuteScalar()!, "Legacy child row.");
}
finally { if (args.Length == 0) File.Delete(legacy); }

string created = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".empty.sdf";
builder.DataSource = created;
builder.InitialLcid = 1033;
using (var engine = new SqlCeEngine(builder.ConnectionString))
{
    engine.CreateDatabase();
    try
    {
        Check(engine.Verify(), "New SDF failed verification.");
        var bytes = File.ReadAllBytes(created);
        Check(bytes.Length == 65536 && BitConverter.ToInt32(bytes, 40) == 1033, "Initial extent or locale.");
        try { engine.CreateDatabase(); throw new Exception("Overwrote an existing database."); }
        catch (IOException) { }
        Check(bytes.SequenceEqual(File.ReadAllBytes(created)), "Changed existing database.");
        using var empty = new SqlCeConnection(builder.ConnectionString);
        empty.Open();
        empty.Close();
        if (args.Length == 0)
        {
            bytes[3 * 4096 + 100] ^= 1;
            File.WriteAllBytes(created, bytes);
            Check(!engine.Verify(), "Accepted corrupt catalog.");
        }
    }
    finally { if (args.Length == 0) File.Delete(created); }
}

string schema = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0] + ".schema.sdf";
builder.DataSource = schema;
using (var engine = new SqlCeEngine(builder.ConnectionString)) engine.CreateDatabase();
try
{
    using var db = new SqlCeConnection(builder.ConnectionString);
    db.Open();
    using var ddl = db.CreateCommand();
    ddl.CommandText = "CREATE TABLE Products (Id bigint PRIMARY KEY, Title nvarchar(60), Price money, Available bit)";
    using (var tx = db.BeginTransaction())
    {
        ddl.Transaction = tx;
        Check(ddl.ExecuteNonQuery() == -1, "DDL result.");
        tx.Rollback();
    }
    ddl.Transaction = null;
    ddl.ExecuteNonQuery();
    try { ddl.ExecuteNonQuery(); throw new Exception("Duplicate table allowed."); }
    catch (InvalidOperationException) { }
    ddl.CommandText = "CREATE TABLE Rejected (Q int, q bigint)";
    try { ddl.ExecuteNonQuery(); throw new Exception("Duplicate column allowed."); }
    catch (ArgumentException) { }
    ddl.CommandText = "CREATE TABLE Unsupported (Id int DEFAULT UnknownFunction())";
    try { ddl.ExecuteNonQuery(); throw new Exception("Discarded a constraint."); }
    catch (NotSupportedException) { }
    ddl.CommandText = "INSERT INTO Products VALUES (1, N'茶', 1.2345, 1)";
    Check(ddl.ExecuteNonQuery() == 1, "Insert into new table.");
    using (var tx = db.BeginTransaction())
    {
        using var direct = new SqlCeCommand("Products", db, tx) { CommandType = CommandType.TableDirect };
        using (var results = direct.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
        {
            var record = results.CreateRecord();
            Check(record.FieldCount == 4, "Record shape.");
            record.SetValue(0, 9000000000L);
            record.SetValue(1, "initial");
            record.SetValue(2, 20.25m);
            record.SetValue(3, false);
            results.Insert(record);
            Check(results.ReadLast() && results.GetInt64(0) == 9000000000L, "Table-direct insertion.");
        }
        using var projection = new SqlCeCommand("SELECT Title FROM Products WHERE Id = @id", db, tx);
        projection.Parameters.AddWithValue("@id", 9000000000L);
        using (var results = projection.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            Check(results.Read() && results.GetString(0) == "initial", "Filtered result set.");
            results.SetValue(0, "changed");
            results.Update();
        }
        tx.Commit(CommitMode.Immediate);
    }
    using (var adapter = new SqlCeDataAdapter("SELECT * FROM Products WHERE Id = 9000000000", db))
    {
        var filled = new DataTable();
        Check(adapter.Fill(filled) == 1 && (string)filled.Rows[0]["Title"] == "changed" &&
            (decimal)filled.Rows[0]["Price"] == 20.25m, "Adapter fill after projected update.");
    }
    ddl.CommandText = "CREATE TABLE [Order Details] (Item_Id bigint, Quantity smallint NOT NULL UNIQUE, Discount numeric(10,2), CONSTRAINT PK_Order PRIMARY KEY(Item_Id,Quantity), CONSTRAINT FK_Order FOREIGN KEY(Item_Id) REFERENCES Products(Id) ON DELETE CASCADE)";
    ddl.ExecuteNonQuery();
    for (int i = 0; i < 16; i++)
    {
        ddl.CommandText = $"CREATE TABLE Batch{i} (Id bigint PRIMARY KEY, Description nvarchar(32), Value1 smallint, Value2 int)";
        ddl.ExecuteNonQuery();
        ddl.CommandText = $"INSERT INTO Batch{i} VALUES({i}, 'batch', 2, 3)";
        ddl.ExecuteNonQuery();
    }
    using (var tx = db.BeginTransaction())
    {
        ddl.Transaction = tx;
        ddl.CommandText = "ALTER TABLE Batch0 ADD Temporary int";
        ddl.ExecuteNonQuery();
        tx.Rollback();
    }
    ddl.Transaction = null;
    ddl.CommandText = "ALTER TABLE Batch0 ADD Missing int NOT NULL";
    try { ddl.ExecuteNonQuery(); throw new Exception("Added required column without a value."); }
    catch (SqlCeException error) when (error.NativeError == 25582) { }
    ddl.CommandText = "ALTER TABLE Batch0 ADD Flag bit, Note nvarchar(20), Stamp bigint, Extra image, RankNo int";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "SELECT * FROM Batch0";
    using (var r = ddl.ExecuteReader())
        Check(r.FieldCount == 9 && r.Read() && r.GetString(1) == "batch" && r.GetInt32(3) == 3 &&
            Enumerable.Range(4, 5).All(r.IsDBNull), "Appended null columns.");
    ddl.CommandText = "UPDATE Batch0 SET Flag = 1, Note = 'appended', Stamp = 9876543210 WHERE Id = 0";
    Check(ddl.ExecuteNonQuery() == 1, "Write added columns.");
    ddl.CommandText = "ALTER TABLE Batch0 ADD Later nvarchar(15)";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "INSERT INTO [Order Details] VALUES(1, 25, 0.75)";
    ddl.ExecuteNonQuery();
    using (var meta = db.CreateCommand())
    {
        meta.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Relationships.sql"));
        using (var r = meta.ExecuteReader())
            Check(r.Read() && (string)r["Dependent"] == "Order Details" && r.GetString(1) == "Item_Id" &&
                r.GetString(2) == "Products" && r.GetString(3) == "CASCADE" && !r.Read(), "Relationship discovery.");
        meta.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'TABLE'";
        Check((int)meta.ExecuteScalar()! == 18, "Table discovery.");
        meta.CommandText = "SELECT INDEX_NAME, COLUMN_NAME, CARDINALITY FROM INFORMATION_SCHEMA.INDEXES " +
            "WHERE TABLE_NAME = @table AND PRIMARY_KEY = 'True' ORDER BY ORDINAL_POSITION DESC";
        meta.Parameters.AddWithValue("@table", "Order Details");
        using (var r = meta.ExecuteReader())
            Check(r.Read() && r.GetString(0) == "PK_Order" && r.GetString(1) == "Quantity" && r.GetInt64(2) == 1 &&
                r.Read() && r.GetString(1) == "Item_Id" && !r.Read(), "Composite primary key metadata.");
        meta.CommandText = "SELECT c.* FROM INFORMATION_SCHEMA.COLUMNS c WHERE c.TABLE_NAME = @table " +
            "AND c.COLUMN_NAME = 'Discount'";
        using (var r = meta.ExecuteReader())
            Check(r.FieldCount == 33 && r.Read() && (short)r["NUMERIC_PRECISION"] == 10 &&
                (short)r["NUMERIC_SCALE"] == 2 && r.IsDBNull(13), "Numeric metadata.");
        meta.CommandText = "SELECT TOP (1) p.Id AS Code FROM Products p INNER JOIN [Order Details] d " +
            "ON p.Id = d.Item_Id WHERE d.Quantity IN (5,25) ORDER BY Code DESC";
        Check((long)meta.ExecuteScalar()! == 1, "Joined filter.");
        meta.CommandText = "SELECT p.Id FROM Products p WHERE NOT EXISTS " +
            "(SELECT 1 FROM [Order Details] d WHERE d.Item_Id = p.Id)";
        Check((long)meta.ExecuteScalar()! == 9000000000, "Correlated absence.");
        meta.CommandText = "SELECT p.Id FROM Products p LEFT OUTER JOIN [Order Details] d " +
            "ON p.Id = d.Item_Id WHERE d.Item_Id IS NULL";
        Check((long)meta.ExecuteScalar()! == 9000000000, "Outer join null extension.");
        meta.CommandText = "SELECT p.Id FROM Products p WHERE EXISTS " +
            "(SELECT * FROM [Order Details] d WHERE d.Item_Id = p.Id AND Quantity = 25)";
        Check((long)meta.ExecuteScalar()! == 1, "Correlated match.");
        using var tx = db.BeginTransaction();
        meta.Transaction = tx;
        meta.CommandText = "UPDATE Products SET Available = 0 WHERE (Id = 1 OR Id = 9000000000) AND Price < 2";
        Check(meta.ExecuteNonQuery() == 1, "Compound update predicate.");
        meta.CommandText = "DELETE FROM Products WHERE Id = 1 AND Title IS NULL OR Price > 100";
        Check(meta.ExecuteNonQuery() == 0, "Delete predicate precedence.");
        meta.CommandText = "DELETE FROM Products WHERE NOT EXISTS " +
            "(SELECT d.Item_Id FROM [Order Details] d WHERE d.Item_Id = Products.Id)";
        Check(meta.ExecuteNonQuery() == 1, "Delete without a matching child.");
        tx.Rollback();
    }
    SchemaTests.Run(db);
    IndexCursorTests.Run(db);
    AdapterTests.Run(db);
    ddl.CommandText = "CREATE TABLE Tree (Id bigint PRIMARY KEY, ParentId bigint, Title nvarchar(32), " +
        "CONSTRAINT FK_Tree FOREIGN KEY(ParentId) REFERENCES Tree(Id))";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "INSERT INTO Tree VALUES(1, NULL, 'root')";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "INSERT INTO Tree VALUES(2, 1, 'child')";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "UPDATE Tree SET Title = 'updated' WHERE Id = 1";
    Check(ddl.ExecuteNonQuery() == 1, "Self reference title update.");
    ddl.CommandText = "DELETE FROM Tree WHERE Id = 1";
    try { ddl.ExecuteNonQuery(); throw new Exception("Deleted a referenced row."); }
    catch (SqlCeException e) when (e.NativeError == 25025) { }
    ddl.CommandText = "UPDATE Tree SET ParentId = 99 WHERE Id = 2";
    try { ddl.ExecuteNonQuery(); throw new Exception("Orphan self reference accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25026) { }
    ddl.CommandText = "SELECT MAX(p.Id) FROM Products AS p";
    Check(await ddl.ExecuteScalarAsync() is 9000000000L, "Async bigint maximum.");
    ddl.CommandText = "SELECT MIN(ParentId) FROM Tree";
    Check(await ddl.ExecuteScalarAsync() is 1L, "Minimum skips NULL.");
    ddl.CommandText = "SELECT COUNT(ParentId) FROM Tree";
    Check(await ddl.ExecuteScalarAsync() is 1, "Count non-null keys.");
    ddl.CommandText = "CREATE TABLE Tags (Id bigint, Name nvarchar(1024), Data image, PRIMARY KEY(Id,Name))";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "SELECT MAX(Id) FROM Tags";
    Check(await ddl.ExecuteScalarAsync() is DBNull, "Empty maximum.");
    ddl.CommandText = "INSERT INTO Tags VALUES(8, @label, NULL)";
    var label = ddl.Parameters.Add("@label", SqlDbType.NVarChar);
    foreach (string value in new[] { "Zone1.Group[3].Item", "Site:Main/Unit-4", "A_B+7", "a#2", "Field(2)" })
    {
        label.Value = value;
        ddl.ExecuteNonQuery();
    }
    ddl.Parameters.Clear();
    using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
    {
        ddl.Transaction = tx;
        ddl.CommandText = "CREATE TABLE Scratch (Id bigint PRIMARY KEY, Payload image)";
        ddl.ExecuteNonQuery();
        ddl.CommandText = "INSERT INTO Scratch VALUES (1,@payload)";
        ddl.Parameters.AddWithValue("@payload", new byte[10000]);
        ddl.ExecuteNonQuery();
        ddl.Parameters.Clear();
        ddl.CommandText = "DROP TABLE Scratch";
        ddl.ExecuteNonQuery();
        tx.Commit(CommitMode.Immediate);
    }
    ddl.Transaction = null;
    ddl.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'Scratch'";
    Check((int)ddl.ExecuteScalar()! == 0, "Committed drop.");
    ddl.CommandText = "DROP TABLE Products";
    try { ddl.ExecuteNonQuery(); throw new Exception("Dropped referenced table."); }
    catch (InvalidOperationException) { }
    using (var tx = db.BeginTransaction())
    {
        ddl.Transaction = tx;
        ddl.CommandText = "DROP TABLE Tags";
        ddl.ExecuteNonQuery();
        tx.Rollback();
    }
    ddl.Transaction = null;
    ddl.CommandText = "CREATE TABLE Journal (Id bigint PRIMARY KEY, Started datetime, Title nvarchar(4000), " +
        "Note nvarchar(4000), Summary nvarchar(3200))";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "INSERT INTO Journal (Id, Started) VALUES (1, GETDATE())";
    var before = DateTime.Now.AddSeconds(-1);
    ddl.ExecuteNonQuery();
    ddl.CommandText = "ALTER TABLE Journal ADD Archived bit, Code integer, Token uniqueidentifier";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "SELECT Started FROM Journal WHERE Id = 1";
    var time = (DateTime)ddl.ExecuteScalar()!;
    Check(time >= before && time <= DateTime.Now.AddSeconds(1), "Server timestamp.");
    ddl.CommandText = "INSERT INTO Journal (Id, Started, Title, Note) VALUES (2, GETDATE(), @text, @text)";
    ddl.Parameters.AddWithValue("@text", new string('x', 4000));
    ddl.ExecuteNonQuery();
    ddl.CommandText = "SELECT Note FROM Journal WHERE Id = 2 AND Started <= GETDATE()";
    Check((string)ddl.ExecuteScalar()! == new string('x', 4000), "Compressed text spanning pages.");
    ddl.CommandText = "UPDATE Journal SET Title = @text, Note = @text WHERE Id = 2";
    ddl.Parameters["@text"].Value = new string('界', 4000);
    try { ddl.ExecuteNonQuery(); throw new Exception("Oversized row accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25027) { }
    ddl.Parameters.Clear();
    ddl.CommandText = "CREATE TABLE Boundary (Id bigint, Content varbinary(8000), Tail varbinary(100))";
    ddl.ExecuteNonQuery();
    ddl.CommandText = "INSERT INTO Boundary VALUES (1, @bytes, @end)";
    ddl.Parameters.AddWithValue("@bytes", new byte[8000]);
    ddl.Parameters.AddWithValue("@end", new byte[47]);
    ddl.ExecuteNonQuery();
    ddl.Parameters["@end"].Value = new byte[48];
    try { ddl.ExecuteNonQuery(); throw new Exception("One byte over row limit accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25027) { }
    ddl.Parameters.Clear();
    ddl.CommandText = "INSERT INTO [Order Details] VALUES(3, 5, 0.25)";
    try { ddl.ExecuteNonQuery(); throw new Exception("Orphan record accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25026) { }
    using (var tx = db.BeginTransaction())
    {
        ddl.Transaction = tx;
        ddl.CommandText = "DELETE FROM Products WHERE Id = 1";
        Check(ddl.ExecuteNonQuery() == 1, "Parent delete.");
        ddl.CommandText = "SELECT COUNT(*) FROM [Order Details]";
        Check((int)ddl.ExecuteScalar()! == 0, "Cascading delete.");
        tx.Rollback();
    }
    ddl.Transaction = null;
    ddl.CommandText = "INSERT INTO [Order Details] VALUES(9000000000, 25, 0.25)";
    try { ddl.ExecuteNonQuery(); throw new Exception("Unique constraint ignored."); }
    catch (SqlCeException e) when (e.NativeError == 25016) { }
    db.Close();
    db.Open();
    ddl.CommandText = "SELECT Title FROM Products WHERE Id = 1";
    Check((string)ddl.ExecuteScalar()! == "茶", "Lost managed schema after reopen.");
    ddl.CommandText = "SELECT Discount FROM [Order Details] WHERE Item_Id = 1";
    Check((decimal)ddl.ExecuteScalar()! == 0.75m, "Second managed table.");
    void ExecuteDdlOrDml(string sql)
    {
        ddl.CommandText = sql;
        ddl.ExecuteNonQuery();
    }
    ExecuteDdlOrDml("CREATE TABLE Ranks (Id int, GroupId int, Score int, CONSTRAINT PK_Ranks PRIMARY KEY(Id))");
    ExecuteDdlOrDml("INSERT INTO Ranks VALUES (1, 2, 5)");
    ExecuteDdlOrDml("INSERT INTO Ranks VALUES (2, 1, 7)");
    ExecuteDdlOrDml("INSERT INTO Ranks VALUES (3, 1, 9)");
    try { ExecuteDdlOrDml("CREATE UNIQUE INDEX IX_Group ON Ranks(GroupId)"); throw new Exception("Duplicate index accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25016) { }
    ExecuteDdlOrDml("CREATE INDEX IX_Group ON Ranks(GroupId)");
    ExecuteDdlOrDml("CREATE INDEX IX_Order ON Ranks(GroupId ASC, Score DESC)");
    ExecuteDdlOrDml("DROP INDEX Ranks.IX_Group");
    ExecuteDdlOrDml("CREATE UNIQUE INDEX UX_Score ON Ranks(Score DESC)");
    try { ExecuteDdlOrDml("DROP INDEX Ranks.PK_Ranks"); throw new Exception("Dropped primary key."); }
    catch (InvalidOperationException) { }
    try { ExecuteDdlOrDml("INSERT INTO Ranks VALUES (4, 2, 7)"); throw new Exception("Duplicate accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25016) { }
    ExecuteDdlOrDml("INSERT INTO Ranks VALUES (4, 2, 8)");
    using (var tx = ddl.Connection!.BeginTransaction())
    {
        ddl.Transaction = tx;
        ExecuteDdlOrDml("DROP INDEX Ranks.IX_Order");
        tx.Rollback();
    }
    ddl.Transaction = null;
    using (var ordered = new SqlCeCommand("Ranks", ddl.Connection) { CommandType = CommandType.TableDirect, IndexName = "IX_Order" })
    using (var rows = ordered.ExecuteReader())
        foreach (int id in new[] { 3, 2, 4, 1 })
            Check(rows.Read() && rows.GetInt32(0) == id, "Mixed index order after rollback.");
    BindingTests.Run(ddl.Connection!);
    ExecuteDdlOrDml("CREATE TABLE Tickets (Id int IDENTITY(17,3) PRIMARY KEY, Payload int)");
    ExecuteDdlOrDml("CREATE TABLE Countdown (Payload int, Id bigint IDENTITY(5000000000,-2))");
    object? Scalar(string sql)
    {
        ddl.CommandText = sql;
        return ddl.ExecuteScalar();
    }
    Check(Scalar("SELECT @@IDENTITY") is DBNull, "Unexpected initial identity.");
    ExecuteDdlOrDml("INSERT INTO Tickets(Payload) VALUES(10)");
    Check(Scalar("SELECT @@IDENTITY AS LastId") is 17m, "First identity.");
    using (var tx = ddl.Connection!.BeginTransaction())
    {
        ddl.Transaction = tx;
        Check(Scalar("SELECT @@IDENTITY") is DBNull, "Transaction inherited session identity.");
        ExecuteDdlOrDml("INSERT INTO Tickets(Payload) VALUES(20)");
        Check(Scalar("SELECT @@IDENTITY") is 20m, "Transaction identity.");
        tx.Rollback();
    }
    ddl.Transaction = null;
    Check(Scalar("SELECT @@IDENTITY") is 17m, "Session identity changed on rollback.");
    ExecuteDdlOrDml("INSERT INTO Tickets(Payload) VALUES(30)");
    Check(Scalar("SELECT @@IDENTITY") is 23m, "Reused rolled back identity.");
    ExecuteDdlOrDml("DELETE Tickets WHERE Id=23");
    Check(Scalar("SELECT AUTOINC_NEXT FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Tickets' AND COLUMN_NAME='Id'")
        is 26L, "Identity metadata after delete.");
    ddl.CommandText = "SELECT * FROM Countdown";
    using (var cursor = ddl.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
    {
        var record = cursor.CreateRecord();
        record.SetInt32(0, 7);
        cursor.Insert(record, DbInsertOptions.PositionOnInsertedRow);
        Check(cursor.GetInt64(1) == 5000000000L, "Cursor identity.");
        var metadata = cursor.GetSchemaTable()!.Rows[1];
        Check((bool)metadata["IsIdentity"] && (bool)metadata["IsReadOnly"] && (bool)metadata["IsAutoIncrement"],
            "Generated column schema.");
        cursor.SetInt32(0, 8);
        cursor.Update();
    }
    try { ExecuteDdlOrDml("INSERT INTO Countdown(Id) VALUES(5)"); throw new Exception("Explicit identity accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25004) { }
    Check(Scalar("SELECT @@IDENTITY") is 4999999998m, "Failed statement identity.");
    try { ExecuteDdlOrDml("UPDATE Countdown SET Id=9"); throw new Exception("Identity update accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25546) { }
    ExecuteDdlOrDml("SET IDENTITY_INSERT Tickets ON");
    try { ExecuteDdlOrDml("SET IDENTITY_INSERT Countdown ON"); throw new Exception("Two identity overrides."); }
    catch (SqlCeException e) when (e.NativeError == 25135) { }
    try { ExecuteDdlOrDml("INSERT INTO Tickets(Payload) VALUES(8)"); throw new Exception("Missing explicit ID."); }
    catch (SqlCeException e) when (e.NativeError == 25005) { }
    ExecuteDdlOrDml("INSERT INTO Tickets(Id,Payload) VALUES(100,8)");
    Check(Scalar("SELECT @@IDENTITY") is 4999999998m, "Explicit ID changed session value.");
    using (var tx = ddl.Connection!.BeginTransaction())
    {
        ddl.Transaction = tx;
        ExecuteDdlOrDml("SET IDENTITY_INSERT Countdown ON");
        ExecuteDdlOrDml("INSERT INTO Countdown VALUES(91,70)");
        Check(Scalar("SELECT @@IDENTITY") is DBNull, "Explicit ID changed transaction value.");
        tx.Commit();
    }
    ddl.Transaction = null;
    ExecuteDdlOrDml("INSERT INTO Tickets VALUES(101,9)");
    ExecuteDdlOrDml("SET IDENTITY_INSERT Tickets OFF");
    Check(Scalar("SELECT MAX(Id) FROM Tickets") is 101, "Explicit identity lost.");
    ExecuteDdlOrDml("CREATE TABLE Settings (Id int PRIMARY KEY, V int CONSTRAINT D_V DEFAULT (12), " +
        "Label nvarchar(20) DEFAULT N'茶''s', Stamp datetime DEFAULT GETDATE(), Token uniqueidentifier DEFAULT NEWID())");
    ExecuteDdlOrDml("INSERT INTO Settings(Id,V) VALUES(1, NULL)");
    Check(Scalar("SELECT V FROM Settings WHERE Id=1") is DBNull, "Explicit NULL replaced by default.");
    ExecuteDdlOrDml("ALTER TABLE Settings ADD Enabled bit NOT NULL DEFAULT 1");
    Check(Scalar("SELECT Enabled FROM Settings WHERE Id=1") is true, "Missing default on existing row.");
    ExecuteDdlOrDml("UPDATE Settings SET V=DEFAULT WHERE Id=1");
    Check(Scalar("SELECT V FROM Settings WHERE Id=1") is 12, "UPDATE DEFAULT failed.");
    Check(Scalar("SELECT COLUMN_DEFAULT FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Settings' AND COLUMN_NAME='V'")
        is "(12)", "Default expression metadata.");
    ddl.CommandText = "SELECT Id,V FROM Settings";
    using (var cursor = ddl.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
    {
        var record = cursor.CreateRecord();
        record.SetInt32(0, 2);
        cursor.Insert(record, DbInsertOptions.PositionOnInsertedRow);
        Check(cursor.GetInt32(1) == 12, "Unset field default.");
        record.SetInt32(0, 3);
        record.SetValue(1, DBNull.Value);
        cursor.Insert(record, DbInsertOptions.PositionOnInsertedRow);
        Check(cursor.IsDBNull(1), "Explicit cursor NULL.");
        cursor.SetDefault(1);
        cursor.Update();
    }
    Check(Scalar("SELECT COUNT(*) FROM Settings WHERE V=12 AND Label=N'茶''s'") is 3, "Projected cursor defaults.");
    Check(Scalar("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_NAME='Settings'") is 1,
        "Default leaked into constraint metadata.");
    ddl.Connection!.Close();
    string compact = schema + ".compact.sdf";
    string protectedCopy = "Data Source=" + compact + ";Password=RoundTrip123";
    using var maintenance = new SqlCeEngine("Data Source=" + schema);
    byte[] originalSchema = File.ReadAllBytes(schema);
    maintenance.Compact(protectedCopy);
    try
    {
        Check(originalSchema.SequenceEqual(File.ReadAllBytes(schema)), "Compact changed the source.");
        using var copy = new SqlCeEngine(protectedCopy);
        using var plain = new SqlCeEngine("Data Source=" + compact);
        copy.Compact(null);
        Check(copy.Verify(VerifyOption.Enhanced) && !plain.Verify(), "Compact lost encryption.");
        copy.Compact("");
        Check(plain.Verify() && !copy.Verify(), "Empty destination should remove encryption.");
        plain.Compact("Password=RoundTrip123");
        long length = new FileInfo(compact).Length;
        using (var file = File.OpenWrite(compact)) file.SetLength(length + 65536);
        copy.Shrink();
        Check(new FileInfo(compact).Length <= length && copy.Verify(VerifyOption.Enhanced), "Shrink encrypted file.");
        byte[] intact = File.ReadAllBytes(compact);
        try { maintenance.Compact(protectedCopy); throw new Exception("Overwrote compact destination."); }
        catch (IOException) { }
        Check(intact.SequenceEqual(File.ReadAllBytes(compact)), "Failed compact changed the target.");
    }
    finally { if (args.Length == 0) File.Delete(compact); }
}
finally { if (args.Length == 0) File.Delete(schema); }

var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf");
string path = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0];
RepairTests.Run(path, args.Length == 0);
LargeValueTests.Write(path, args.Length == 0);
HeapDirectoryTests.Create(path + ".reused.sdf", args.Length == 0);
var source = File.ReadAllBytes(fixture);
var chainedFixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Chained.sdf");
string chainedCopy = path + ".chained.sdf";
File.Copy(chainedFixture, chainedCopy);
try
{
    using var chained = new SqlCeConnection("Data Source=" + chainedCopy);
    chained.Open();
    using var read = new SqlCeCommand("SELECT Id, Name, Qty FROM Items", chained);
    using var rows = read.ExecuteReader();
    int total = 0;
    while (rows.Read())
    {
        Check(rows.GetInt32(0) == 1 && rows.GetString(1) == new string('a', 60) &&
            rows.GetInt32(2) == 10, "Chained row reconstruction.");
        total++;
    }
    Check(total == 160, "Expected 160 native rows including two spanning pages.");
}
finally { File.Delete(chainedCopy); }

foreach (bool create in new[] { false, true })
{
    string secure = path + (create ? ".newsecure.sdf" : ".secure.sdf");
    string settings = "Data Source=" + secure + ";Password=RoundTrip123;Max Database Size=1024";
    using var engine = new SqlCeEngine(settings);
    if (create) engine.CreateDatabase();
    else File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Protected.sdf"), secure);
    try
    {
        Check(engine.Verify(), "Encrypted verification.");
        if (!create)
        {
            int RootAddress() => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                File.ReadAllBytes(secure).AsSpan(44)) & 0xfffff;
            int oldRoot = RootAddress();
            engine.Shrink();
            Check(RootAddress() < oldRoot && engine.Verify(VerifyOption.Enhanced), "Relocate native pages.");
        }
        foreach (string supplied in new[] { "", "wrong" })
        {
            using var invalid = new SqlCeConnection("Data Source=" + secure + ";Password=" + supplied);
            try { invalid.Open(); throw new Exception("Invalid password accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25028) { }
        }
        using var db = new SqlCeConnection(settings);
        db.Open();
        Check(!db.ConnectionString.Contains("RoundTrip123"), "Password visible after open.");
        using var query = db.CreateCommand();
        if (create)
        {
            query.CommandText = "CREATE TABLE Items (Id int PRIMARY KEY, Name nvarchar(60), Qty int, Extra nvarchar(10))";
            query.ExecuteNonQuery();
        }
        using (var tx = db.BeginTransaction())
        {
            query.Transaction = tx;
            query.CommandText = "INSERT INTO Items VALUES(77, 'encrypted text', 45, NULL)";
            query.ExecuteNonQuery();
            tx.Commit();
        }
        query.Transaction = null;
        db.Close();
        Check(File.ReadAllBytes(secure).AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes("encrypted text")) < 0,
            "Unencrypted payload.");
        db.Open();
        query.CommandText = "SELECT Name FROM Items WHERE Id = 77";
        Check((string)query.ExecuteScalar()! == "encrypted text", "Encrypted reopen.");
        if (create)
        {
            InsertBatchTests.Run(db);
            DeferredInsertTests.Run(db);
        }
    }
    finally { if (args.Length == 0) File.Delete(secure); }
}

string relational = path + ".relations.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Relations.sdf"), relational);
try
{
    using var db = new SqlCeConnection("Data Source=" + relational);
    db.Open();
    using var query = new SqlCeCommand(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Relationships.sql")), db);
    using (var r = query.ExecuteReader())
        Check(r.Read() && r.GetString(0) == "B" && r.GetString(1) == "Ref" && r.GetString(2) == "A" &&
            r.GetString(3) == "NO ACTION" && !r.Read(), "Native relationship discovery.");
    query.CommandText = "DELETE FROM A WHERE Id = 2";
    try { query.ExecuteNonQuery(); throw new Exception("Referenced parent removed."); }
    catch (SqlCeException e) when (e.NativeError == 25025 && e.Errors[0].ErrorParameters[0] == "FK_B") { }
    query.CommandText = "UPDATE B SET Ref = 9 WHERE Id = 1";
    try { query.ExecuteNonQuery(); throw new Exception("Orphan update."); }
    catch (SqlCeException e) when (e.NativeError == 25026) { }
    query.CommandText = "UPDATE B SET Ref = NULL WHERE Id = 1";
    Check(query.ExecuteNonQuery() == 1, "Nullable foreign key.");
    query.CommandText = "DELETE FROM A WHERE Id = 2";
    Check(query.ExecuteNonQuery() == 1, "Unreferenced parent delete.");
}
finally { File.Delete(relational); }

string split = path + ".split.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Split.sdf"), split);
try
{
    using var verifySplit = new SqlCeEngine("Data Source=" + split);
    Check(verifySplit.Verify(VerifyOption.Enhanced), "Verify native prefix-compressed split index.");
    using var db = new SqlCeConnection("Data Source=" + split);
    db.Open();
    void CheckSplitRange()
    {
        using var direct = new SqlCeCommand("Items", db)
            { CommandType = CommandType.TableDirect, IndexName = "PK__Items__0000000000000006" };
        direct.SetRange(DbRangeOptions.Default, [900L], [910L]);
        using var reader = direct.ExecuteReader();
        Check(reader.Seek(DbSeekOptions.FirstEqual, 905L) && reader.Read() && reader.GetInt64(0) == 905,
            "Seek in later index leaf.");
        for (long i = 906; i <= 910; i++)
            Check(reader.Read() && reader.GetInt64(0) == i, "Later leaf range.");
        Check(!reader.Read(), "Read past later leaf range.");
    }
    CheckSplitRange();
    using var query = new SqlCeCommand("UPDATE Items SET Id = -50 WHERE Id = 500", db);
    Check(query.ExecuteNonQuery() == 1, "Rebuild native split index.");
    query.CommandText = "INSERT INTO Items VALUES(500, 7)";
    Check(query.ExecuteNonQuery() == 1, "Insert into split index.");
    CheckSplitRange();
    void CheckHeapOrder()
    {
        var expected = new List<long>();
        using (var scan = new SqlCeCommand("SELECT Id FROM Items", db))
        using (var reader = scan.ExecuteReader())
            while (reader.Read())
                if (reader.GetInt64(0) < 800) expected.Add(reader.GetInt64(0));
        Check(expected.Count > 500 && expected.IndexOf(-50) > 0, "Split fixture has non-monotonic keys.");
        using var range = new SqlCeCommand("SELECT Id FROM Items WHERE Id < 800", db);
        using var matches = range.ExecuteReader();
        foreach (long id in expected)
            Check(matches.Read() && matches.GetInt64(0) == id, "Range changed heap order.");
        Check(!matches.Read(), "Extra row in split range.");
    }
    CheckHeapOrder();
    db.Close();
    db.Open();
    CheckHeapOrder();
    query.CommandText = "INSERT INTO Items VALUES(950, 1)";
    try { query.ExecuteNonQuery(); throw new Exception("Duplicate in later leaf accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25016) { }
    using var transaction = db.BeginTransaction();
    query.Transaction = transaction;
    query.CommandText = "DELETE FROM Items WHERE V = 3";
    Check(query.ExecuteNonQuery() == 950, "Collapse split index.");
    query.CommandText = "SELECT COUNT(*) FROM Items";
    Check((int)query.ExecuteScalar()! == 1, "Collapsed index row count.");
    transaction.Rollback();
    db.Close();
    Check(verifySplit.Verify(VerifyOption.Enhanced), "Verify rewritten split index.");
}
finally { if (args.Length == 0) File.Delete(split); }

string indexed = path + ".indexed.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Indexed.sdf"), indexed);
try
{
    using var db = new SqlCeConnection("Data Source=" + indexed);
    db.Open();
    using var query = new SqlCeCommand("SELECT COUNT(*) FROM T", db);
    Check((int)query.ExecuteScalar()! == 4, "Native primary key table.");
    query.CommandText = "INSERT INTO T VALUES(42, 'duplicate', 1)";
    try { query.ExecuteNonQuery(); throw new Exception("Duplicate key accepted."); }
    catch (SqlCeException e) when (e.NativeError == 25016 && e.HResult == -2147217873 &&
        e.Errors.Count == 1 && e.Errors[0].ErrorParameters[1] == "PK_T") { }
    query.CommandText = "DELETE FROM T WHERE Id = -3";
    Check(query.ExecuteNonQuery() == 1, "Indexed delete.");
    query.CommandText = "UPDATE T SET Id = -10 WHERE Id = 42";
    Check(query.ExecuteNonQuery() == 1, "Indexed update.");
    query.CommandText = "INSERT INTO T VALUES(7, 'new', 3)";
    Check(query.ExecuteNonQuery() == 1, "Indexed insert.");
}
finally { if (args.Length == 0) File.Delete(indexed); }

string mixed = path + ".mixed.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mixed.sdf"), mixed);
try
{
    using var db = new SqlCeConnection("Data Source=" + mixed);
    db.Open();
    using var command = new SqlCeCommand("SELECT * FROM Mixed", db);
    ResultSetTests.Run(db);
    using (var metadata = command.ExecuteReader(CommandBehavior.SchemaOnly))
    {
        var info = metadata.GetSchemaTable();
        Check(!metadata.Read() && info.Rows.Count == 15 && (int)info.Rows[11]["ColumnSize"] == 8 &&
            (short)info.Rows[9]["NumericPrecision"] == 19 && (short)info.Rows[13]["NumericScale"] == 3 &&
            ((SqlCeType)info.Rows[13]["ProviderType"]).SqlDbType == SqlDbType.Decimal &&
            metadata.GetProviderSpecificFieldType(4) == typeof(System.Data.SqlTypes.SqlSingle) &&
            metadata.GetDataTypeName(14) == "NVarChar", "Reader schema metadata.");
    }
    using (var row = command.ExecuteReader())
    {
        Check(row.Read() && row.GetByte(0) == 250 && row.GetInt16(1) == -123 && row.GetInt32(2) == 321 &&
            row.GetInt64(3) == 1234567890123 && row.GetFloat(4) == 1.5f && row.GetDouble(5) == -2.25 &&
            row.GetGuid(6) == Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "Numeric and GUID fields.");
        Check(((byte[])row[7]).SequenceEqual(new byte[] { 16, 171 }) && row.GetBoolean(8) &&
            row.GetDecimal(9) == -1.2345m && row.GetDateTime(10) == new DateTime(2000, 1, 2, 3, 4, 5) &&
            row.GetString(11) == "Hi      " && ((byte[])row[12]).Length == 9 &&
            row.GetDecimal(13) == -123.456m && row.GetString(14) == "Abc", "Mixed native types.");
        Check(row.GetSqlByte(0).Value == 250 && row.GetSqlInt16(1).Value == -123 &&
            row.GetSqlInt32(2).Value == 321 && row.GetSqlInt64(3).Value == 1234567890123 &&
            row.GetSqlSingle(4).Value == 1.5f && row.GetSqlDouble(5).Value == -2.25 &&
            row.GetSqlGuid(6).Value == row.GetGuid(6) && row.GetSqlBinary(7).Value[1] == 171 &&
            row.GetSqlBoolean(8).Value && row.GetSqlMoney(9).Value == -1.2345m &&
            row.GetSqlDateTime(10).Value == row.GetDateTime(10) &&
            row.GetSqlDecimal(13).Value == -123.456m && row.GetSqlString(14).Value == "Abc",
            "Typed SQL getters.");
        Check(row.Read() && row.GetSqlInt32(2).IsNull && row.IsDBNull(0) && !row.GetBoolean(8) && row.GetDecimal(13) == 42.005m,
            "Null and bit maps.");
    }
    command.CommandText = "UPDATE Mixed SET B = -234, I = 0, N = 123.458 WHERE C = 321";
    Check(command.ExecuteNonQuery() == 1, "Mixed update.");
}
finally { if (args.Length == 0) File.Delete(mixed); }

string wide = path + ".wide.sdf";
File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Wide.sdf"), wide);
try
{
    using var wideDb = new SqlCeConnection("Data Source=" + wide);
    wideDb.Open();
    using var query = new SqlCeCommand("SELECT Name FROM Items", wideDb);
    Check((string)query.ExecuteScalar()! == new string('東', 3000), "Read native wide row.");
    query.CommandText = "INSERT INTO Items VALUES(2, @wide, 42, 'tail')";
    query.Parameters.AddWithValue("@wide", new string('界', 3500));
    Check(query.ExecuteNonQuery() == 1, "Write spanning row.");
    query.Parameters.Clear();
    query.CommandText = "CREATE INDEX IXWide ON Items(Id)";
    query.ExecuteNonQuery();
    using (var indexedWide = new SqlCeCommand("Items", wideDb) { CommandType = CommandType.TableDirect, IndexName = "IXWide" })
    {
        indexedWide.SetRange(DbRangeOptions.Match, [2], null);
        using var cursor = indexedWide.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable);
        Check(cursor.Read() && cursor.GetString(1) == new string('界', 3500), "Indexed fragment chain.");
        cursor.SetInt32(2, 77);
        cursor.Update();
        Check(cursor.ReadFirst() && cursor.GetInt32(2) == 77 && !cursor.Read(), "Indexed spanning row bookmark.");
    }
    wideDb.Close();
    wideDb.Open();
    query.CommandText = "SELECT Name, Extra FROM Items WHERE Id = 2";
    using var row = query.ExecuteReader();
    Check(row.Read() && row.GetString(0) == new string('界', 3500) && row.GetString(1) == "tail",
        "Reopen spanning row.");
}
finally { if (args.Length == 0) File.Delete(wide); }

string expanded = path + ".growth.sdf";
File.Copy(fixture, expanded);
try
{
    using var growth = new SqlCeConnection("Data Source=" + expanded);
    growth.Open();
    using (var addTable = new SqlCeCommand("CREATE TABLE NewItems (Code int)", growth))
        addTable.ExecuteNonQuery();
    using var tx = growth.BeginTransaction();
    using var insert = new SqlCeCommand("INSERT INTO Items (Id, Name) VALUES (@id, @value)", growth, tx);
    var id = insert.Parameters.Add("@id", SqlDbType.Int);
    insert.Parameters.AddWithValue("@value", new string('x', 60));
    for (int i = 0; i < 1100; i++)
    {
        id.Value = 1000 + i;
        insert.ExecuteNonQuery();
    }
    tx.Commit();
    growth.Close();
    Check(new FileInfo(expanded).Length > source.Length, "Expected extent growth.");
    growth.Open();
    using var count = new SqlCeCommand("SELECT COUNT(*) FROM Items", growth);
    Check((int)count.ExecuteScalar()! == 1102, "Rows missing after growth.");
    count.CommandText = "SELECT Name FROM Items WHERE Id=2099";
    Check((string)count.ExecuteScalar()! == new string('x', 60), "Last allocated page.");
}
finally { if (args.Length == 0) File.Delete(expanded); }

File.Copy(fixture, path);
try
{
    using var connection = new SqlCeConnection("Data Source=" + path);
    connection.Open();
    using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT * FROM [Items]";
    using (SqlCeDataReader reader = cmd.ExecuteReader())
    {
        Check(reader.Read() && reader.GetInt32(0) == 42 && reader.GetString(1) == "hello" &&
            reader.GetInt32(2) == 13 && reader.GetString(3) == "東京", "Native row mismatch.");
        Check(reader.Read() && (string)reader["Name"] == "Grüße" && reader.IsDBNull(2) &&
            reader.IsDBNull(3) && !reader.Read(), "Native null mismatch.");
    }

    cmd.CommandText = "INSERT INTO Items (Id, Name, Qty, Extra) VALUES (@id, @name, 7, 'abc')";
    cmd.Parameters.Add("@id", SqlDbType.Int).Value = 6;
    cmd.Parameters.AddWithValue("@name", "世界");
    Check(cmd.ExecuteNonQuery() == 1, "Insert failed.");
    cmd.CommandText = "UPDATE Items SET Name=N'O''Brien', Qty=NULL WHERE Id=42";
    Check(cmd.ExecuteNonQuery() == 1, "Update failed.");
    using (var tx = connection.BeginTransaction())
    {
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM Items WHERE Id = 5";
        Check(cmd.ExecuteNonQuery() == 1, "Delete failed.");
        cmd.CommandText = "SELECT COUNT(*) FROM Items";
        Check((int)cmd.ExecuteScalar()! == 2, "Uncommitted changes missing.");
        tx.Rollback();
    }
    cmd.Transaction = null;
    Check((int)cmd.ExecuteScalar()! == 3, "Rollback failed.");
    using (var tx = connection.BeginTransaction())
    {
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM Items WHERE Id = 5";
        Check(cmd.ExecuteNonQuery() == 1, "Delete failed.");
        tx.Commit();
    }
    cmd.Transaction = null;
    cmd.CommandText = "DELETE FROM Items WHERE Id = 6 OR Id = 42 UNSUPPORTED";
    try { cmd.ExecuteNonQuery(); throw new Exception("Unsupported statement accepted."); }
    catch (NotSupportedException) { }
    connection.Close();
    connection.Open();
    cmd.CommandText = "SELECT COUNT(*) FROM Items";
    Check((int)cmd.ExecuteScalar()! == 2, "Commit failed.");
    cmd.CommandText = "SELECT Name FROM Items WHERE Id=@id";
    Check((string)cmd.ExecuteScalar()! == "世界", "Insert lost.");
    cmd.Parameters["@id"].Value = 42;
    Check((string)cmd.ExecuteScalar()! == "O'Brien", "Update lost.");

    using (var tx = connection.BeginTransaction())
    {
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO Items (Id, Name) VALUES(15, @name)";
        cmd.Parameters["@name"].Value = new string('a', 60);
        const int inserted = 100;
        for (int i = 0; i < inserted; i++) cmd.ExecuteNonQuery();
        cmd.Parameters["@name"].Value = new string('a', 61);
        try { cmd.ExecuteNonQuery(); throw new Exception("Oversized string accepted."); }
        catch (InvalidOperationException e) when (e.Message.Contains("@name")) { }
        cmd.CommandText = "SELECT COUNT(*) FROM Items";
        Check((int)cmd.ExecuteScalar()! == inserted + 2, "Failed insert changed transaction.");
    }
    cmd.Transaction = null;
    Check((int)cmd.ExecuteScalar()! == 2, "Dispose did not roll back.");
    connection.Close();
    Check(source.SequenceEqual(File.ReadAllBytes(fixture)), "Fixture changed.");
    Console.WriteLine("Native reads, managed DML, commit, rollback, capacity and reopen passed.");

    if (args.Length == 0)
    {
        var corrupt = File.ReadAllBytes(path);
        corrupt[100] ^= 1;
        File.WriteAllBytes(path, corrupt);
        try { connection.Open(); throw new Exception("Bad checksum accepted."); }
        catch (SqlCeException e) when (e.NativeError == 25017) { }
        Check(connection.State == ConnectionState.Closed, "Failed Open left a handle.");
    }
}
finally
{
    if (args.Length == 0) File.Delete(path);
}

static void CheckUnavailableReplication()
{
    static void Unavailable(Action operation)
    {
        try { operation(); throw new Exception("Unavailable replication operation reported success."); }
        catch (NotSupportedException) { }
    }

    string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
    using var r = new SqlCeReplication("invalid", "", "", "publisher", "db", "publication", "subscriber",
        "Data Source=" + path);
    Unavailable(() => r.AddSubscription(AddOption.CreateDatabase));
    Check(!File.Exists(path), "Subscription created a file.");
    try
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"), path);
        var original = File.ReadAllBytes(path);
        Unavailable(() => r.DropSubscription(DropOption.DropDatabase));
        Unavailable(() => r.ReinitializeSubscription(true));
        Unavailable(r.SaveProperties);
        Unavailable(() => r.LoadProperties());
        Unavailable(r.Synchronize);
        var pending = r.BeginSynchronize(null, null);
        Check(pending.AsyncWaitHandle.WaitOne(10000), "Missing asynchronous result.");
        Unavailable(() => r.EndSynchronize(pending));
        Check(original.SequenceEqual(File.ReadAllBytes(path)), "Subscription changed the existing database.");
        string secret = new string('s', 256);
        try { r.InternetPassword = secret; throw new Exception("Oversized password accepted."); }
        catch (SqlCeException e)
        {
            Check(e.NativeError == 28548 && !e.Message.Contains(secret) && e.Errors[0].ErrorParameters[0] == "",
                "Sensitive value in replication error.");
        }
    }
    finally { File.Delete(path); }
}
