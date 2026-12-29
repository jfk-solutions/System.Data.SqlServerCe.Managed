param(
    [Parameter(Mandatory=$true)][string]$Provider,
    [Parameter(Mandatory=$true)][string]$Database
)

$ErrorActionPreference = 'Stop'
# Run in Windows PowerShell with the same architecture as the reference provider.
Add-Type -Path (Resolve-Path $Provider).Path
Add-Type -Path "$PSScriptRoot/ParameterMetadataTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ParameterMetadataTests]::Run()
Add-Type -Path "$PSScriptRoot/IntegralPredicateTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[IntegralPredicateTests]::Run()
Add-Type -Path "$PSScriptRoot/ScaledPredicateTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ScaledPredicateTests]::Run()
[ScaledPredicateTests]::Verify("$Database.scaled-managed")
[ScaledPredicateTests]::Create("$Database.scaled-native")
Add-Type -Path "$PSScriptRoot/IntegerStatisticsTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[IntegerStatisticsTests]::Verify("$Database.hist-managed.sdf")
[IntegerStatisticsTests]::Create("$Database.hist-native.sdf")
Add-Type -Path "$PSScriptRoot/HeapDirectoryTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[HeapDirectoryTests]::Check("$Database.reused.sdf")
Add-Type -Path "$PSScriptRoot/ApiMetadata.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', 'System.Core.dll', (Resolve-Path $Provider).Path)
Add-Type -Path "$PSScriptRoot/RowVersionTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
foreach ($secure in $false, $true) {
    $suffix = if ($secure) { '.batch-secure.sdf;Password=BatchTest123' } else { '.batch.sdf' }
    $batchCs = "Data Source=$Database$suffix"
    $batchEngine = New-Object System.Data.SqlServerCe.SqlCeEngine $batchCs
    try {
        if (!$batchEngine.Verify([System.Data.SqlServerCe.VerifyOption]::Enhanced)) { throw 'Invalid batch file' }
    } finally { $batchEngine.Dispose() }
    $batchDb = New-Object System.Data.SqlServerCe.SqlCeConnection $batchCs
    $digest = [Security.Cryptography.SHA256]::Create()
    try {
        $batchDb.Open()
        $batchQuery = $batchDb.CreateCommand()
        $batchQuery.CommandText = 'SELECT Id, Payload, Marker FROM Blobs ORDER BY Id'
        $batchReader = $batchQuery.ExecuteReader()
        $expected = New-Object byte[] 1048576
        [Random]::new(358).NextBytes($expected)
        for ($i = 0; $i -lt 24; $i++) {
            if (!$batchReader.Read() -or $batchReader.GetInt32(0) -ne $i) { throw 'Missing batch key' }
            $marker = if ($i -in 2,3) { $i + 40 } else { $i + 1 }
            if ($batchReader.GetInt32(2) -ne $marker) { throw 'Incorrect marker' }
            $expected[0] = $i
            $want = [Convert]::ToBase64String($digest.ComputeHash($expected))
            if ($want -cne [Convert]::ToBase64String($digest.ComputeHash($batchReader.GetValue(1)))) {
                throw "Batch payload mismatch at $i"
            }
        }
        if ($batchReader.Read()) { throw 'Unexpected batch row' }
        $batchReader.Close()
    } finally {
        $batchDb.Dispose()
        $digest.Dispose()
    }
}
Write-Output 'Native verification of plain and encrypted batch payloads passed.'
foreach ($number in 0,3,4) {
    foreach ($suffix in '', '.recovered.sdf') {
        $cs = "Data Source=$Database.shadow$number.sdf$suffix"
        if ($number -ne 0) { $cs += ";Password=Shadow123" }
        $engine = New-Object System.Data.SqlServerCe.SqlCeEngine $cs
        try {
            if (!$engine.Verify([System.Data.SqlServerCe.VerifyOption]::Enhanced)) { throw "Invalid shadow file $number" }
        } finally { $engine.Dispose() }
        $db = New-Object System.Data.SqlServerCe.SqlCeConnection $cs
        try {
            $db.Open()
            $q = $db.CreateCommand()
            $q.CommandText = 'SELECT SUM(V) FROM Items'
            $expected = if ($suffix) { 99 } else { 42 }
            if ($q.ExecuteScalar() -ne $expected) { throw 'Unexpected shadow data' }
            $q.CommandText = 'INSERT INTO Items VALUES(257,0)'
            if ($q.ExecuteNonQuery() -ne 1) { throw 'Write after shadow commit failed' }
        } finally { $db.Dispose() }
    }
}
Write-Output 'Native verification, read and write after exclusive shadow commits and recovery passed.'
$windowConnection = "Data Source=$Database.windows.sdf"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $windowConnection
try {
    if (!$engine.Verify([System.Data.SqlServerCe.VerifyOption]::Enhanced)) { throw 'Invalid window result file' }
}
finally { $engine.Dispose() }
$windowDb = New-Object System.Data.SqlServerCe.SqlCeConnection $windowConnection
try {
    $windowDb.Open()
    $windowQuery = $windowDb.CreateCommand()
    $windowQuery.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='#Temp'"
    if ($windowQuery.ExecuteScalar() -ne 0) { throw 'Local table leaked into the native catalog.' }
    $windowQuery.CommandText = 'INSERT INTO ParentTable(Qty) VALUES(DEFAULT)'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native insert after table rename failed' }
    $windowQuery.CommandText = 'SELECT Qty FROM ParentTable WHERE Id=3'
    if ($windowQuery.ExecuteScalar() -ne 7) { throw 'Identity or default lost after table rename' }
    $windowQuery.CommandText = 'DELETE FROM ParentTable WHERE Id=1'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native delete after table rename failed' }
    $windowQuery.CommandText = 'SELECT COUNT(*) FROM Ref'
    if ($windowQuery.ExecuteScalar() -ne 0) { throw 'Foreign key lost after table rename' }
    $windowQuery.CommandText = 'SELECT Points FROM ScoreCopy WHERE Id=2'
    if ($windowQuery.ExecuteScalar() -ne 20) { throw 'Incorrect SELECT INTO result' }
    $windowQuery.CommandText = 'UPDATE ScoreCopy SET Points=30 WHERE Id=2'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native update of SELECT INTO result failed' }
    $windowQuery.CommandText = 'SELECT COUNT(*) FROM SqlCeManagedDefinitions'
    if ($windowQuery.ExecuteScalar() -ne 8) { throw 'Native definition table read failed' }
    $windowQuery.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.INDEXES WHERE INDEX_NAME IN ('IX_Double','IX_Big')"
    if ($windowQuery.ExecuteScalar() -ne 0) { throw 'Managed index leaked into the native catalog' }
    $windowQuery.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='ScoreCopy' AND COLUMN_NAME='Doubled'"
    if ($windowQuery.ExecuteScalar() -ne 0) { throw 'Virtual column leaked into the native schema' }
    $windowQuery.CommandText = 'INSERT INTO Ranked VALUES (99, -1)'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native insert with stored CHECK failed' }
    $windowQuery.CommandText = 'INSERT INTO Changes VALUES(10,4)'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native data write failed' }
    $windowQuery.CommandText = 'SELECT V FROM Changes WHERE Id=10'
    if ($windowQuery.ExecuteScalar() -ne 4) { throw 'Unexpected native trigger execution' }
    $windowQuery.CommandText = 'UPDATE Changes SET V=20 WHERE Id=10'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native update with stored definition failed' }
    $windowQuery.CommandText = 'DELETE FROM Changes WHERE Id=10'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native delete with stored definition failed' }
    $windowQuery.CommandText = 'SELECT SUM(V) FROM AuditChanges'
    if ($windowQuery.ExecuteScalar() -ne 212) { throw 'Native writes changed the managed trigger log' }
    $windowQuery.CommandText = 'INSERT INTO Renamed(K) VALUES(2)'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native insert after rename failed' }
    $windowQuery.CommandText = 'SELECT NewAmount FROM Renamed WHERE K=2'
    if ($windowQuery.ExecuteScalar() -ne 13) { throw 'Default lost after rename' }
    $windowQuery.CommandText = 'SELECT Seq FROM Ranked WHERE Id=2'
    if ($windowQuery.ExecuteScalar() -ne 3) { throw 'Incorrect window result' }
    $windowQuery.CommandText = 'SELECT V FROM Totals WHERE Id=3'
    $totals = $windowQuery.ExecuteReader()
    try {
        if (!$totals.Read() -or $totals.GetSqlDecimal(0).ToString() -ne '0.000000000000000000000000000001') {
            throw 'Lost precision in the persisted sliding window sum'
        }
    } finally { $totals.Dispose() }
    $windowQuery.CommandText = 'UPDATE Ranked SET Seq=9 WHERE Id=2'
    if ($windowQuery.ExecuteNonQuery() -ne 1) { throw 'Native update of window result failed' }
}
finally { $windowDb.Dispose() }
Write-Output 'Native verification, read and write of managed window results passed.'
[RowVersionTests]::Change("$Database.rv.sdf")
[RowVersionTests]::Create("$Database.rv-native.sdf")
[ApiMetadata]::Export("$Database.api.txt")
Add-Type -Path "$PSScriptRoot/ConnectionOptionTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ConnectionOptionTests]::Run()
Add-Type -Path "$PSScriptRoot/LockEscalationTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[LockEscalationTests]::Run()
Add-Type -Path "$PSScriptRoot/LockHintTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[LockHintTests]::Run()
Add-Type -Path @(
    "$PSScriptRoot/ParallelUpdateTests.cs", "$PSScriptRoot/SharedForeignKeyTests.cs",
    "$PSScriptRoot/AlternateReferenceTests.cs", "$PSScriptRoot/PartialReferenceTests.cs",
    "$PSScriptRoot/AlternateOriginTests.cs", "$PSScriptRoot/MultiplePathTests.cs",
    "$PSScriptRoot/IndexedCascadeTests.cs",
    "$PSScriptRoot/UnchangedKeyTests.cs", "$PSScriptRoot/CascadeLeafTests.cs", "$PSScriptRoot/DefaultLeafTests.cs", "$PSScriptRoot/IndirectLeafTests.cs", "$PSScriptRoot/DuplicateLeafTests.cs"
) -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ParallelUpdateTests]::Run()
[ParallelUpdateTests]::VerifyPacked("$Database.parallel.sdf")
Add-Type -Path "$PSScriptRoot/TempFileLimitTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[TempFileLimitTests]::Run()
Add-Type -Path "$PSScriptRoot/AutoShrinkTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[AutoShrinkTests]::Verify("$Database.shrink-managed.sdf", 7, $true)
[AutoShrinkTests]::Create("$Database.shrink-native.sdf", 2, $false)
[AutoShrinkTests]::Boundaries("$Database.shrink-native.sdf")
Add-Type -Path "$PSScriptRoot/BuilderTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[IO.File]::WriteAllText("$Database.builder.txt", [BuilderTests]::Run())
Add-Type -Path "$PSScriptRoot/SchemaMetadataTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[IO.File]::WriteAllText("$Database.schema.txt", [SchemaMetadataTests]::Run())
Add-Type -Path "$PSScriptRoot/PageParityTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[PageParityTests]::Prepare("$Database.pages.sdf", $false)
[PageParityTests]::Prepare("$Database.pages-encrypted.sdf", $true)
[PageParityTests]::Prepare("$Database.pages-engine.sdf", $true, $true)
[PageParityTests]::CheckImmediateHeader("$Database.pages.sdf", $false)
[PageParityTests]::CheckImmediateHeader("$Database.pages-encrypted.sdf", $true)
[PageParityTests]::CheckImmediateHeader("$Database.pages-engine.sdf", $true)
[PageParityTests]::CheckInterruptedHeader("$Database.pages.sdf", $false)
[PageParityTests]::CheckInterruptedHeader("$Database.pages-encrypted.sdf", $true)
[PageParityTests]::CheckInterruptedHeader("$Database.pages-engine.sdf", $true)
Add-Type -Path "$PSScriptRoot/MapParityTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[MapParityTests]::Prepare("$Database.maps.sdf", $false, $false)
[MapParityTests]::Prepare("$Database.maps-encrypted.sdf", $true, $false)
[MapParityTests]::Prepare("$Database.maps-engine.sdf", $true, $true)
Add-Type -Path "$PSScriptRoot/DdlTransactionTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[DdlTransactionTests]::Run("$Database.ddl.sdf")
Write-Output 'Native DDL rollback, disposal and commit passed.'
Add-Type -Path "$PSScriptRoot/UnionTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[UnionTests]::Run("$Database.union.sdf", $false)
[UnionTests]::CompareTypes("$Database.union.txt", $true)
Write-Output 'Native UNION, ordering, subqueries and insert checks passed.'
Add-Type -Path "$PSScriptRoot/CommandPreparationTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[CommandPreparationTests]::Run("$Database.cmd.sdf")
Write-Output 'Native command preparation, rebinding and disposal passed.'
Add-Type -Path "$PSScriptRoot/HyphenOrderTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[HyphenOrderTests]::Run()
Write-Output 'Native hyphen ordering and result counts passed.'
Add-Type -Path "$PSScriptRoot/FlushIntervalTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[FlushIntervalTests]::Run("$PSScriptRoot/Fixtures/Items.sdf")
Write-Output 'Native flush interval, peer visibility and immediate commit passed.'
Add-Type -Path "$PSScriptRoot/TransactionCursorTests.cs" -ReferencedAssemblies @(
    'System.Transactions.dll', 'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[TransactionCursorTests]::Run("$Database.cursors.sdf")
Write-Output 'Native transaction completion and cursor lifetime passed.'
Add-Type -Path "$PSScriptRoot/NullRangeTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[NullRangeTests]::Run("$Database.nullrange.sdf")
Add-Type -Path "$PSScriptRoot/IndexedUpdateTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[IndexedUpdateTests]::RestoreDeleted("$Database.deletes.sdf", $false)
[IndexedUpdateTests]::RestoreDeleted("$Database.deletes-encrypted.sdf", $true)
[IndexedUpdateTests]::Change("$Database.updates.sdf", $false)
[IndexedUpdateTests]::Change("$Database.updates-encrypted.sdf", $true)
Write-Output 'Native verification, ordered scan and write after indexed updates passed.'
Add-Type -Path "$PSScriptRoot/LongKeyTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[LongKeyTests]::Check("$Database.long.sdf")
[LongKeyTests]::Create("$Database.long-native.sdf")
Write-Output 'Native long key seeks, checksum collisions and references passed.'
Add-Type -Path "$PSScriptRoot/DeepIndexTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[DeepIndexTests]::Change("$Database.deep.sdf")
[DeepIndexTests]::Create("$Database.deep-native.sdf")
Write-Output 'Native multi-level index traversal, range, seek and insert passed.'
Add-Type -Path "$PSScriptRoot/CatalogPrefixTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[CatalogPrefixTests]::Verify("$Database.prefix.sdf")
Write-Output 'Native wide catalog reads and transactional DDL passed.'
Add-Type -Path "$PSScriptRoot/ReaderStateTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ReaderStateTests]::Run()
Write-Output 'Native forward, scrollable and table-direct reader states passed.'
Add-Type -Path "$PSScriptRoot/DataDirectoryTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[DataDirectoryTests]::Run()
Add-Type -Path "$PSScriptRoot/RemoteAccessTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[RemoteAccessTests]::Run()
Add-Type -Path "$PSScriptRoot/EncryptionModeTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[EncryptionModeTests]::Change("$Database.engine.sdf")
[EncryptionModeTests]::Create("$Database.engine-native.sdf")
[EncryptionModeTests]::Change("$Database.engine-managed.sdf")
[EncryptionModeTests]::Verify("$Database.engine-managed.sdf")
Write-Output 'Native Engine Default verification, modification, shrink and compact passed.'
Add-Type -Path "$PSScriptRoot/NumericComparison.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', 'System.Core.dll', (Resolve-Path $Provider).Path)
[NumericComparison]::Run("$Database.numeric.txt", $true)
Add-Type -Path "$PSScriptRoot/LargeParameterTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[LargeParameterTests]::Verify($true, 0)
[LargeParameterTests]::Verify($false, 0)
[LargeParameterTests]::CreateCursorUpdates("$Database.cursor-updates.sdf")

Add-Type -Path "$PSScriptRoot/ParameterWriteMatrix.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ParameterWriteMatrix]::Verify("$PSScriptRoot/SqlCe4.parameter-writes")
[ParameterWriteMatrix]::VerifyWidths("$PSScriptRoot/SqlCe4.width-writes")
[ParameterWriteMatrix]::VerifyWide("$PSScriptRoot/SqlCe4.wide-writes")
[ParameterWriteMatrix]::VerifyTyped("$PSScriptRoot/SqlCe4.typed-writes", $false)
[ParameterWriteMatrix]::VerifyTyped("$PSScriptRoot/SqlCe4.date-guid-writes", $true)

Add-Type -Path "$PSScriptRoot/TextConversionMatrix.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[TextConversionMatrix]::Verify("$PSScriptRoot/SqlCe4.money", $false)
[TextConversionMatrix]::VerifyVariableMoney("$PSScriptRoot/SqlCe4.money")
[TextConversionMatrix]::Verify("$PSScriptRoot/SqlCe4.integers", $true)
[TextConversionMatrix]::VerifyFloating("$PSScriptRoot/SqlCe4.floating", $false)
[TextConversionMatrix]::VerifyNumerics("$PSScriptRoot/SqlCe4.numeric-text", $false)
Add-Type -Path "$PSScriptRoot/DateConversionMatrix.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[TextConversionMatrix]::VerifyDates("$PSScriptRoot/SqlCe4.dates")
[DateConversionMatrix]::Verify("$PSScriptRoot/SqlCe4.dates")
Add-Type -Path "$PSScriptRoot/AlterConversionMatrix.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[AlterConversionMatrix]::Verify("$PSScriptRoot/SqlCe4.alter", $false)
Add-Type -Path "$PSScriptRoot/AlterColumnTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[AlterColumnTests]::Verify("$Database.alter.sdf")
[AlterColumnTests]::Change("$Database.alter-ms.sdf")
[AlterColumnTests]::Create("$Database.alter-native.sdf")
Copy-Item -LiteralPath "$Database.alter-native.sdf" -Destination "$Database.alter-managed.sdf"
[AlterColumnTests]::Change("$Database.alter-native.sdf")
Write-Output 'Native column type changes and defaults, dependency checks and rollback passed.'
Add-Type -Path "$PSScriptRoot/DropColumnTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[DropColumnTests]::Verify("$Database.drop.sdf")
[DropColumnTests]::Change("$Database.drop-ms.sdf")
[DropColumnTests]::Create("$Database.drop-native.sdf")
Copy-Item -LiteralPath "$Database.drop-native.sdf" -Destination "$Database.drop-managed.sdf"
[DropColumnTests]::Change("$Database.drop-native.sdf")
Write-Output 'Native column removal, dependency checks and rollback passed.'
Add-Type -Path "$PSScriptRoot/AlterConstraintTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[AlterConstraintTests]::Change("$Database.keys.sdf")
[AlterConstraintTests]::Create("$Database.keys-native.sdf")
[AlterConstraintTests]::Compact("$Database.keys-native.sdf")
Write-Output 'Native constraint creation, enforcement, rollback and removal passed.'
Add-Type -Path "$PSScriptRoot/InsertSelectTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[InsertSelectTests]::Verify("$Database.copy.sdf")
[InsertSelectTests]::Create("$Database.copy-native.sdf")
Write-Output 'Native INSERT SELECT, atomic failure, identity counters and rollback passed.'
$connectionString = "Data Source=$( (Resolve-Path $Database).Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Native verification failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT Id, Name, Qty, Extra FROM Items ORDER BY Id"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetInt32(0) -ne 6 -or
        $reader.GetString(1) -cne "$([char]0x4e16)$([char]0x754c)" -or
        $reader.GetInt32(2) -ne 7 -or $reader.GetString(3) -cne 'abc') {
        throw 'Native INSERT result mismatch.'
    }
    if (!$reader.Read() -or $reader.GetInt32(0) -ne 42 -or
        $reader.GetString(1) -cne "O'Brien" -or !$reader.IsDBNull(2) -or
        $reader.GetString(3) -cne "$([char]0x6771)$([char]0x4eac)") {
        throw 'Native UPDATE result mismatch.'
    }
    if ($reader.Read()) { throw 'Native DELETE result mismatch.' }
    $reader.Dispose()
    $other = New-Object System.Data.SqlServerCe.SqlCeConnection "$connectionString;Default Lock Timeout=100"
    try {
        $other.Open()
        $writer = $other.CreateCommand()
        foreach ($level in 'Unspecified','ReadCommitted','RepeatableRead','Serializable') {
            $tx = $connection.BeginTransaction([System.Data.IsolationLevel]$level)
            try {
                $command.Transaction = $tx
                $command.CommandText = 'SELECT Qty FROM Items WHERE Id=6'
                if ($tx.IsolationLevel -ne $level -or $command.ExecuteScalar() -ne 7) { throw 'Isolation read failed.' }
                foreach ($sql in 'UPDATE Items SET Qty=9 WHERE Id=6','INSERT INTO Items(Id,Qty) VALUES(88,5)') {
                    $attempt = $other.BeginTransaction()
                    try {
                        $writer.Transaction = $attempt
                        $writer.CommandText = $sql
                        $blocked = $level -eq 'Serializable' -or ($level -eq 'RepeatableRead' -and $sql.StartsWith('UPDATE'))
                        try {
                            if ($writer.ExecuteNonQuery() -ne 1 -or $blocked) { throw "Unexpected write at $level" }
                        }
                        catch {
                            $errorDetail = $_.Exception.GetBaseException()
                            if (!$blocked -or $errorDetail -isnot [System.Data.SqlServerCe.SqlCeLockTimeoutException] -or
                                $errorDetail.NativeError -ne 25090) { throw }
                        }
                    }
                    finally { $attempt.Rollback(); $attempt.Dispose() }
                }
            }
            finally { $tx.Rollback(); $tx.Dispose(); $command.Transaction = $null }
        }
        Write-Output 'Native isolation levels and lock conflicts passed.'
    }
    finally { $other.Dispose() }
    $command.CommandText = "INSERT INTO Items VALUES(99, 'native', 5, NULL)"
    if ($command.ExecuteNonQuery() -ne 1) { throw 'Native insert failed.' }
    $connection.Close()
    if (!$engine.Verify()) { throw 'Verification after native insert failed.' }
    Write-Output 'Native verification, managed CRUD results and native insert passed.'
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

# Open a file initialized entirely by managed code and populate its empty catalog.
$connectionString = "Data Source=$( (Resolve-Path "$Database.empty.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Native verification of new database failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "CREATE TABLE Created (Id int NOT NULL, Label nvarchar(60))"
    [void]$command.ExecuteNonQuery()
    $command.CommandText = "INSERT INTO Created VALUES(17, 'native')"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Failed to write to new database." }
    $connection.Close()
    if (!$engine.Verify()) { throw "Verification after native DDL failed." }
    Write-Output "Managed database creation and native DDL passed."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

$connectionString = "Data Source=$( (Resolve-Path "$Database.growth.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Native verification after managed heap growth failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT COUNT(*) FROM Items"
    if ($command.ExecuteScalar() -ne 1102) { throw "Native row count after growth failed." }
    $command.CommandText = "SELECT Name FROM Items WHERE Id = 2099"
    if ($command.ExecuteScalar() -ne ('x' * 60)) { throw "Native last page failed." }
    $command.CommandText = "INSERT INTO Items VALUES(3000, 'native', 5, NULL)"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Native insert after managed growth failed." }
    $connection.Close()
    if (!$engine.Verify()) { throw "Verification after growth and native insert failed." }
    Write-Output "Managed heap growth and native insert passed."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

$connectionString = "Data Source=$( (Resolve-Path "$Database.wide.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Verification of wide records failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT Name, Extra, Qty FROM Items WHERE Id = 2"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetString(0) -cne ([string][char]0x754c * 3500) -or
        $reader.GetString(1) -cne 'tail' -or $reader.GetInt32(2) -ne 77) { throw "Native read of wide record failed." }
    $reader.Dispose()
    $command.CommandText = "SELECT COUNT(*) FROM Items WHERE Id = 1"
    if ($command.ExecuteScalar() -ne 2) { throw "Original wide rows missing." }
    Write-Output "Managed spanning record passed native verification."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

$connectionString = "Data Source=$( (Resolve-Path "$Database.mixed.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Verification of mixed records failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT * FROM Mixed WHERE C = 321"
    $reader = $command.ExecuteReader()
    $schema = $reader.GetSchemaTable()
    if ($schema.Rows.Count -ne 15 -or $schema.Rows[11].ColumnSize -ne 8 -or
        $schema.Rows[9].NumericPrecision -ne 19 -or $schema.Rows[13].NumericScale -ne 3 -or
        $schema.Rows[13].ProviderType.SqlDbType -ne [System.Data.SqlDbType]::Decimal -or
        $reader.GetProviderSpecificFieldType(4) -ne [System.Data.SqlTypes.SqlSingle] -or
        $reader.GetDataTypeName(14) -cne "NVarChar") { throw "Native schema mismatch." }
    if (!$reader.Read() -or $reader.GetByte(0) -ne 250 -or $reader.GetInt16(1) -ne -234 -or
        $reader.GetInt64(3) -ne 1234567890123 -or $reader.GetFloat(4) -ne 1.5 -or
        $reader.GetDouble(5) -ne -2.25 -or $reader.GetGuid(6) -ne [guid]'00112233-4455-6677-8899-aabbccddeeff' -or
        $reader[7][1] -ne 171 -or $reader.GetBoolean(8) -or $reader.GetDecimal(9) -ne -1.2345 -or
        $reader.GetDateTime(10) -ne [datetime]'2000-01-02T03:04:05' -or $reader.GetString(11) -ne 'Hi      ' -or
        $reader[12][1] -ne 52 -or $reader.GetDecimal(13) -ne 123.458 -or $reader.GetString(14) -cne 'Abc') {
        throw 'Mixed record did not survive managed update.'
    }
    $reader.Dispose()
    $command.CommandText = "SELECT * FROM Mixed"
    $cursor = $command.ExecuteResultSet([System.Data.SqlServerCe.ResultSetOptions]3)
    try {
        $record = $cursor.CreateRecord()
        $sizes = @(1, 2, 4, 8, 4, 8, 16, 20, 1, 8, 8, 8, 9, 9, 10)
        foreach ($i in 0..14) {
            if ($cursor.GetSqlMetaData($i).MaxLength -ne $sizes[$i] -or
                $record.GetSqlMetaData($i).MaxLength -ne $sizes[$i]) { throw "Cursor metadata mismatch." }
        }
        if ($record.GetSqlMetaData(13).Adjust([decimal]1.2346) -ne [decimal]1.235) {
            throw "Decimal adjustment mismatch."
        }
        if (!$record.IsDBNull(2) -or $record.IsSetAsDefault(2)) { throw "New record mismatch." }
        $record.SetValue(2, "123")
        if ($record.GetInt32(2) -ne 123) { throw "Record conversion mismatch." }
        $record.SetString(14, "abcdef")
        $record.SetChars(14, 2, [char[]]"XY", 0, 2)
        $record.SetValue(7, [byte[]](10,20,30))
        $record.SetBytes(7, 1, [byte[]](1,2,3), 1, 1)
        if ($record.GetString(14) -cne "abXYef" -or $record.GetSqlBinary(7).Value[1] -ne 2) {
            throw "Partial record update mismatch."
        }
        if (!$cursor.ReadFirst()) { throw "Missing mixed record." }
        $before = $cursor.GetInt32(2)
        $cursor.SetSqlInt32(2, [System.Data.SqlTypes.SqlInt32]123)
        if ($cursor.GetSqlInt32(2).Value -ne 123 -or !$cursor.ReadFirst() -or $cursor.GetInt32(2) -ne $before) {
            throw "Pending edit mismatch."
        }
    }
    finally { $cursor.Dispose() }
    Write-Output "Managed mixed-type update and cursor behavior passed native verification."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

function Assert-RankOrder($connection) {
    $command = $connection.CreateCommand()
    $command.CommandType = [System.Data.CommandType]::TableDirect
    $command.CommandText = 'Ranks'
    $command.IndexName = 'IX_Order'
    $reader = $command.ExecuteReader()
    foreach ($id in 3,2,4,1) {
        if (!$reader.Read() -or $reader.GetInt32(0) -ne $id) { throw 'Composite index order mismatch.' }
    }
    $reader.Dispose()
    $command.Dispose()
}

$connectionString = "Data Source=$( (Resolve-Path "$Database.schema.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Verification of managed catalog failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    Assert-RankOrder $connection
    $command.CommandText = 'CREATE INDEX IX_Native ON Ranks(Score DESC, Id)'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = Get-Content -Raw "$PSScriptRoot/Relationships.sql"
    $reader = $command.ExecuteReader()
    $relations = @()
    while ($reader.Read()) {
        $relations += ($reader.GetString(0), $reader.GetString(1), $reader.GetString(2), $reader.GetString(3) -join '|')
    }
    if ($relations.Count -ne 2 -or $relations -cnotcontains "Order Details|Item_Id|Products|CASCADE" -or
        $relations -cnotcontains "Tree|ParentId|Tree|NO ACTION") {
        throw "Native relationship discovery failed."
    }
    $reader.Dispose()
    foreach ($i in 0..15) {
        $command.CommandText = "SELECT Description FROM Batch$i WHERE Id = $i"
        if ($command.ExecuteScalar() -cne "batch") { throw "Catalog page mismatch." }
    }
    $command.CommandText = "SELECT p.Title FROM Tree c INNER JOIN Tree p ON p.Id = c.ParentId WHERE c.Id = 2"
    if ($command.ExecuteScalar() -cne "updated") { throw "Native self reference mismatch." }
    $command.CommandText = "DELETE FROM Tree WHERE Id = 1"
    try {
        $command.ExecuteNonQuery()
        throw "Native engine deleted a referenced row."
    }
    catch {
        if ($_.Exception.GetBaseException().NativeError -ne 25025) { throw }
    }
    $filters = [string[]]::new(4)
    $filters[2] = "Order Details"
    $filters[3] = "PK_Order"
    if ($connection.GetSchema().Rows.Count -ne 10 -or $connection.GetSchema("Restrictions").Rows.Count -ne 21 -or
        $connection.GetSchema("Indexes", $filters).Rows.Count -ne 1 -or
        $connection.GetSchema("IndexColumns", $filters).Rows.Count -ne 2) { throw "Native schema collections mismatch." }
    $adapter = New-Object System.Data.SqlServerCe.SqlCeDataAdapter "SELECT * FROM Records", $connection
    $builder = New-Object System.Data.SqlServerCe.SqlCeCommandBuilder $adapter
    try {
        $insert = "INSERT INTO [Records] ([Id], [Tag], [Qty], [Code]) VALUES (@p1, @p2, @p3, @p4)"
        if ($builder.GetInsertCommand().CommandText -cne $insert -or
            $builder.GetUpdateCommand().Parameters.Count -ne 10 -or
            $builder.GetDeleteCommand().Parameters.Count -ne 6) { throw "Native command generation mismatch." }
        $command.CommandText = "SELECT Tag FROM Records WHERE Id = 7"
        if ($command.ExecuteScalar() -cne "external") { throw "Native read after adapter conflict failed." }
    }
    finally {
        $builder.Dispose()
        $adapter.Dispose()
    }
    $indexed = $connection.CreateCommand()
    $indexed.CommandType = [System.Data.CommandType]::TableDirect
    $indexed.CommandText = "Codes"
    $indexed.IndexName = "PK_Codes"
    $reader = $indexed.ExecuteReader()
    $labels = @("aa","ab","ab","bbb","aa","zz")
    $i = 0
    foreach ($mode in 1,2,4,8,16,32) {
        if (!$reader.Seek($mode, [object[]]@(3)) -or !$reader.Read() -or $reader.GetString(1) -cne $labels[$i]) {
            throw "Native seek mismatch."
        }
        $i++
    }
    $reader.Dispose()
    $indexed.SetRange(8, [object[]]@(3,"a"), $null)
    $reader = $indexed.ExecuteReader()
    if (!$reader.Read() -or $reader.GetString(1) -cne "aa" -or !$reader.Read() -or
        $reader.GetString(1) -cne "ab" -or $reader.GetInt32(2) -ne 15 -or $reader.Read()) {
        throw "Native prefix range mismatch."
    }
    $reader.Dispose()
    $indexed.Dispose()
    $command.CommandText = "SELECT MAX(Id) FROM Products"
    if ($command.ExecuteScalar() -ne 9000000000) { throw "Native maximum mismatch." }
    $command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'Scratch'"
    if ($command.ExecuteScalar() -ne 0) { throw "Native drop mismatch." }
    foreach ($value in 'Zone1.Group[3].Item', 'Site:Main/Unit-4', 'A_B+7', 'a#2', 'Field(2)') {
        $command.CommandText = "SELECT Name FROM Tags WHERE Id = 8 AND Name = '$value'"
        if ($command.ExecuteScalar() -cne $value) { throw "Native punctuation key lookup failed." }
        $command.CommandText = "INSERT INTO Tags VALUES (8, '$value', NULL)"
        try {
            $command.ExecuteNonQuery()
            throw "Duplicate punctuation key accepted."
        }
        catch {
            if ($_.Exception.GetBaseException().NativeError -ne 25016) { throw }
        }
    }
    $command.CommandText = "SELECT Started, Title, Note FROM Journal WHERE Id = 2"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.IsDBNull(0) -or $reader.GetString(1) -cne ('x' * 4000) -or
        $reader.GetString(2) -cne ('x' * 4000)) { throw "Compressed wide row mismatch." }
    $reader.Dispose()
    $command.CommandText = "SELECT Content, Tail FROM Boundary WHERE Id = 1"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetValue(0).Length -ne 8000 -or $reader.GetValue(1).Length -ne 47 -or
        $reader.Read()) { throw "Row size boundary mismatch." }
    $reader.Dispose()
    $command.CommandText = "SELECT Flag, Note, Stamp, Later FROM Batch0 WHERE Id = 0"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or !$reader.GetBoolean(0) -or $reader.GetString(1) -cne "appended" -or
        $reader.GetInt64(2) -ne 9876543210 -or !$reader.IsDBNull(3)) { throw "Native ALTER verification failed." }
    $reader.Dispose()
    $command.CommandText = "UPDATE Batch0 SET Later = 'native' WHERE Id = 0"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Native update of appended column failed." }
    $command.CommandText = "SELECT Title, Price, Available FROM Products WHERE Id = 1"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetString(0) -cne [string][char]0x8336 -or
        $reader.GetDecimal(1) -ne 1.2345 -or !$reader.GetBoolean(2)) { throw "Native schema read failed." }
    $reader.Dispose()
    $command.CommandText = "SELECT Title FROM Products WHERE Id = 9000000000 AND Price = 20.25"
    if ($command.ExecuteScalar() -cne "changed") { throw "Native result set verification failed." }
    $command.CommandText = "SELECT p.Id FROM Products p WHERE NOT EXISTS (SELECT 1 FROM [Order Details] d WHERE d.Item_Id = p.Id)"
    if ($command.ExecuteScalar() -ne 9000000000) { throw "Native correlated subquery mismatch." }
    $command.CommandText = "SELECT p.Id FROM Products p LEFT OUTER JOIN [Order Details] d ON p.Id = d.Item_Id WHERE d.Item_Id IS NULL"
    if ($command.ExecuteScalar() -ne 9000000000) { throw "Native outer join mismatch." }
    $command.CommandText = "SELECT Discount FROM [Order Details] WHERE Item_Id = 1"
    if ($command.ExecuteScalar() -ne 0.75) { throw "Second native table read failed." }
    $command.CommandText = "INSERT INTO Products VALUES(2, 'native', 5.25, 0)"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Native write to managed schema failed." }
    foreach ($sql in @("INSERT INTO Products VALUES(1, 'duplicate', 1, 0)",
                       "INSERT INTO [Order Details] VALUES(2, 25, 0.1)")) {
        $command.CommandText = $sql
        try {
            [void]$command.ExecuteNonQuery()
            throw "Native provider accepted duplicate key."
        }
        catch {
            if ($_.Exception.InnerException.NativeError -ne 25016) { throw }
        }
    }
    $command.CommandText = "INSERT INTO [Order Details] VALUES(999, 13, 0.1)"
    try { [void]$command.ExecuteNonQuery(); throw "Native provider accepted orphan." }
    catch { if ($_.Exception.InnerException.NativeError -ne 25026) { throw } }
    $command.CommandText = "DELETE FROM Products WHERE Id = 1"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Native parent delete failed." }
    $command.CommandText = "SELECT COUNT(*) FROM [Order Details]"
    if ($command.ExecuteScalar() -ne 0) { throw "Native cascade failed." }
    $command.CommandText = "CREATE TABLE NativeExtension (KeyId int NOT NULL)"
    [void]$command.ExecuteNonQuery()
    $command.CommandText = "INSERT INTO NativeExtension VALUES(12345)"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Native catalog extension failed." }
    $connection.Close()
    if (!$engine.Verify()) { throw "Verification after native write failed." }
    Write-Output "Managed CREATE TABLE passed native reads, writes and verification."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

$connectionString = "Data Source=$( (Resolve-Path "$Database.indexed.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Indexed verification failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandType = [System.Data.CommandType]::TableDirect
    $command.CommandText = "T"
    $command.IndexName = "PK_T"
    $reader = $command.ExecuteReader()
    foreach ($id in -10,0,7,1000) {
        if (!$reader.Read() -or $reader.GetInt32(0) -ne $id) { throw "Primary key order mismatch." }
        if ($id -eq 7 -and $reader.GetString(1) -cne "new") { throw "Index row pointer mismatch." }
    }
    if ($reader.Read()) { throw "Stale primary key." }
    $reader.Dispose()
    Write-Output "Managed index maintenance passed native ordered scan."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

foreach ($suffix in '.secure.sdf', '.newsecure.sdf') {
    $connectionString = "Data Source=$( (Resolve-Path "$Database$suffix").Path );Password=RoundTrip123"
    $engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
    $connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
    try {
        if (!$engine.Verify()) { throw "Encrypted verification failed." }
        $connection.Open()
        $command = $connection.CreateCommand()
        if ($suffix -eq ".newsecure.sdf") {
            $command.CommandText = "SELECT COUNT(*) FROM DeferredRows"
            if ($command.ExecuteScalar() -ne 5004) { throw "Native deferred count mismatch." }
            $command.CommandText = "SELECT Payload FROM DeferredRows WHERE Id = 5003"
            if ([BitConverter]::ToInt64($command.ExecuteScalar(), 0) -ne 5003) { throw "Deferred payload mismatch." }
            $command.CommandText = "SELECT COUNT(*) FROM Entries"
            if ($command.ExecuteScalar() -ne 5000) { throw "Native batch count mismatch." }
            $command.CommandText = "SELECT Payload FROM Entries WHERE Id = 5000"
            if ($command.ExecuteScalar().Length -ne 9500) { throw "Native batch payload mismatch." }
            $command.CommandText = "SELECT COUNT(*) FROM Entries WHERE OwnerId = 2"
            if ($command.ExecuteScalar() -ne 1) { throw "Native parent key mismatch." }
        }
        $command.CommandText = "SELECT Name FROM Items WHERE Id = 77"
        if ($command.ExecuteScalar() -cne "encrypted text") { throw "Encrypted read failed." }
        $command.CommandText = "UPDATE Items SET Qty = 55 WHERE Id = 77"
        if ($command.ExecuteNonQuery() -ne 1) { throw "Encrypted update failed." }
        $connection.Close()
        if (!$engine.Verify()) { throw "Encrypted update verification failed." }
        Write-Output "Encrypted file passed native read and update."
    }
    finally {
        $connection.Dispose()
        $engine.Dispose()
    }
}

$connectionString = "Data Source=$( (Resolve-Path "$Database.split.sdf").Path )"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Split index verification failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT INDEX_NAME FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME = 'Items'"
    $index = $command.ExecuteScalar()
    $command.CommandType = [System.Data.CommandType]::TableDirect
    $command.CommandText = "Items"
    $command.IndexName = $index
    $reader = $command.ExecuteReader()
    foreach ($id in @(-50) + (1..950)) {
        if (!$reader.Read() -or $reader.GetInt64(0) -ne $id) { throw "Split scan mismatch at $id." }
        if ($id -eq 500 -and $reader.GetInt32(1) -ne 7) { throw "Split pointer mismatch." }
    }
    if ($reader.Read()) { throw "Unexpected extra index entry." }
    foreach ($id in -50, 269, 270, 271, 500, 540, 541, 811, 950) {
        if (!$reader.Seek([System.Data.SqlServerCe.DbSeekOptions]::FirstEqual, [object[]]@([long]$id)) -or
            !$reader.Read() -or $reader.GetInt64(0) -ne $id) { throw "Native index seek failed at $id." }
    }
    $reader.Dispose()
    Write-Output "Managed split index passed native ordered scan."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

foreach ($large in $false, $true) {
    $suffix = if ($large) { ".large.sdf" } else { ".payloads.sdf" }
    $connectionString = "Data Source=$( (Resolve-Path "$Database$suffix").Path )"
    if ($large) { $connectionString += ";Password=RoundTrip123" }
    $engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
    $connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
    $hash = [System.Security.Cryptography.SHA256]::Create()
    try {
        if (!$engine.Verify()) { throw "Large value verification failed." }
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = "SELECT Payload, Notes, Label FROM Payloads WHERE Id = 77"
        $reader = $command.ExecuteReader()
        if (!$reader.Read()) { throw "Large value row missing." }
        $expected = if ($large) { "71a0ecdee1e0adcb824771fd95dff3a8d43c7e70c751c3a612abd243c5f606e9" }
                    else { "630aaa218cf96a5cb0d1f18a32ec81c6accf664f258a28c1cd2393e771b084f9" }
        $actual = [BitConverter]::ToString($hash.ComputeHash([byte[]]$reader[0])).Replace("-", "")
        if ($actual -ne $expected -or $reader.GetString(1) -cne ([string][char]0x754c * 4097) -or
            $reader.GetString(2) -cne "new") { throw "Large value content mismatch." }
        $reader.Dispose()
        if (!$large) {
            $command.CommandText = "SELECT Payload, Notes FROM Payloads WHERE Id = 4081"
            $reader = $command.ExecuteReader()
            if (!$reader.Read() -or $reader[0].Length -ne 248 -or !$reader.IsDBNull(1)) {
                throw "Inline replacement failed."
            }
            $reader.Dispose()
        }
        $command.CommandText = "UPDATE Payloads SET Notes = N'native' WHERE Id = 77"
        if ($command.ExecuteNonQuery() -ne 1) { throw "Native large value update failed." }
        $connection.Close()
        if (!$engine.Verify()) { throw "Native verification after large value update failed." }
        Write-Output "Managed IMAGE and NTEXT passed native verification ($suffix)."
    }
    finally {
        $hash.Dispose()
        $connection.Dispose()
        $engine.Dispose()
    }
}

$connectionString = "Data Source=$Database.upgrade.sdf"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify()) { throw "Native verification of upgraded database failed." }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT g.Title FROM Groups g INNER JOIN Entries e ON g.Id = e.GroupId WHERE e.Active = 1"
    if ($command.ExecuteScalar() -cne "first") { throw "Native read after upgrade failed." }
    $command.CommandText = "DELETE FROM Groups WHERE Id = 42"
    if ($command.ExecuteNonQuery() -ne 1) { throw "Native delete after upgrade failed." }
    $command.CommandText = "SELECT COUNT(*) FROM Entries"
    if ($command.ExecuteScalar() -ne 0) { throw "Native cascade after upgrade failed." }
    Write-Output "Upgraded CE 3.5 tables passed native verification, join and cascade."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

$connectionString = "Data Source=$Database.schema.sdf.compact.sdf;Password=RoundTrip123"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify('Enhanced')) { throw 'Native enhanced verification after shrink failed.' }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = 'SELECT Discount FROM [Order Details] WHERE Item_Id = 1'
    if ($command.ExecuteScalar() -ne 0.75) { throw 'Lost decimal during compact.' }
    $command.CommandText = 'DELETE FROM Products WHERE Id = 1'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = 'SELECT COUNT(*) FROM [Order Details]'
    if ($command.ExecuteScalar() -ne 0) { throw 'Lost cascade during compact.' }
    Assert-RankOrder $connection
    $command = $connection.CreateCommand()
    $command.CommandText = 'INSERT INTO Ranks VALUES (5, 3, 8)'
    try { [void]$command.ExecuteNonQuery(); throw 'Duplicate score accepted.' }
    catch { if ($_.Exception.GetBaseException().NativeError -ne 25016) { throw } }
    $command.CommandText = 'DROP INDEX Ranks.UX_Score'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = 'INSERT INTO Ranks VALUES (5, 3, 8)'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = 'INSERT INTO Tickets(Payload) VALUES(40)'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = 'SELECT @@IDENTITY'
    if ($command.ExecuteScalar() -ne 26) { throw 'Identity sequence changed during compact.' }
    $command.CommandText = 'INSERT INTO Countdown(Payload) VALUES(9)'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = 'SELECT @@IDENTITY'
    if ($command.ExecuteScalar() -ne 4999999996) { throw 'Descending identity mismatch.' }
    Write-Output 'Native int and bigint identity generation passed.'
    $command.CommandText = 'INSERT INTO Settings(Id) VALUES(4)'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = 'SELECT V,Label,Stamp,Token,Enabled FROM Settings WHERE Id=4'
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetInt32(0) -ne 12 -or
        $reader.GetString(1) -cne "$([char]0x8336)'s" -or $reader.IsDBNull(2) -or
        $reader.GetGuid(3) -eq [guid]::Empty -or !$reader.GetBoolean(4)) {
        throw 'Compacted default expressions failed.'
    }
    $reader.Dispose()
    $command.CommandText = "ALTER TABLE Settings ADD NativeValue int DEFAULT 19"
    [void]$command.ExecuteNonQuery()
    Write-Output 'Native default expressions after compact passed.'
    Write-Output 'Native verification, standalone indexes and cascade after compact and shrink passed.'
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

$connection = New-Object System.Data.SqlServerCe.SqlCeConnection "Data Source=$Database.generated.sdf"
try {
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = 'INSERT INTO Sample(Flag) VALUES(DEFAULT)'
    [void]$command.ExecuteNonQuery()
    $command.CommandText = "SELECT COUNT(*) FROM Sample WHERE Flag=1 AND N='test' AND Id=2"
    if ($command.ExecuteScalar() -ne 1) { throw 'Generated values lost during upgrade.' }
    Write-Output 'Native defaults and identity after upgrade passed.'
}
finally { $connection.Dispose() }

$connectionString = "Data Source=$Database.repair.sdf;Password=RoundTrip123"
$engine = New-Object System.Data.SqlServerCe.SqlCeEngine $connectionString
$connection = New-Object System.Data.SqlServerCe.SqlCeConnection $connectionString
try {
    if (!$engine.Verify('Enhanced')) { throw 'Native verification of repaired database failed.' }
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT INDEX_NAME FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME='Samples'"
    $index = $command.ExecuteScalar()
    $command.CommandType = [System.Data.CommandType]::TableDirect
    $command.CommandText = 'Samples'
    $command.IndexName = $index
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetInt32(0) -ne 1 -or $reader.GetValue(1).Length -ne 6000 -or
        !$reader.Read() -or $reader.GetInt32(0) -ne 2 -or !$reader.IsDBNull(1) -or $reader.Read()) {
        throw 'Repaired index or payload mismatch.'
    }
    $reader.Dispose()
    $command = $connection.CreateCommand()
    $command.CommandText = 'INSERT INTO Samples(Id) VALUES(2)'
    try { [void]$command.ExecuteNonQuery(); throw 'Duplicate in repaired index.' }
    catch { if ($_.Exception.GetBaseException().NativeError -ne 25016) { throw } }
    $command.CommandText = 'INSERT INTO Samples(Id) VALUES(3)'
    [void]$command.ExecuteNonQuery()
    Write-Output 'Native verification, index traversal and insert after repair passed.'
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}

# Exercise the reference repair policies on the same damaged native fixture.
$broken = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString() + '.sdf')
$fixture = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'Fixtures/Items.sdf'))
$fixture[9 * 4096 + 28] = $fixture[9 * 4096 + 28] -bxor 1
try {
    foreach ($mode in 'RecoverAllOrFail','RecoverAllPossibleRows','DeleteCorruptedRows') {
        [IO.File]::WriteAllBytes($broken, $fixture)
        $engine = New-Object System.Data.SqlServerCe.SqlCeEngine "Data Source=$broken"
        try {
            try { $engine.Repair("Data Source=$broken", [System.Data.SqlServerCe.RepairOption]$mode) }
            catch {
                if ($mode -eq 'RecoverAllOrFail' -and $_.Exception.GetBaseException().NativeError -eq 25142) { continue }
                throw
            }
            if ($mode -eq 'RecoverAllOrFail') { throw 'Strict native repair accepted a damaged record.' }
            $connection = New-Object System.Data.SqlServerCe.SqlCeConnection "Data Source=$broken"
            try {
                $connection.Open()
                $command = $connection.CreateCommand()
                $command.CommandText = 'SELECT COUNT(*) FROM Items'
                $expected = if ($mode -eq 'RecoverAllPossibleRows') { 1 } else { 0 }
                if ($command.ExecuteScalar() -ne $expected) { throw "Unexpected native repair result for $mode" }
            }
            finally { $connection.Dispose() }
        }
        finally { $engine.Dispose() }
    }
    Write-Output 'Native damaged record repair policies passed.'
}
finally { [IO.File]::Delete($broken) }

# Exercise the exact same transaction code as the precompiled .NET 10 client.
Add-Type -Path "$PSScriptRoot/Framework/Client.cs","$PSScriptRoot/ReplicationTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll', 'System.Transactions.dll')
[ReplicationTests]::Run()
[Client]::CheckScopes("Data Source=$Database")
[Client]::CheckLocalTransactions("Data Source=$Database")
Write-Output 'Native transaction scopes and explicit enlistment passed.'

Add-Type -Path "$PSScriptRoot/PredicateTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[PredicateTests]::Run("Data Source=$Database")
Write-Output 'Native predicate comparisons passed.'

Add-Type -Path "$PSScriptRoot/CursorRefreshTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[CursorRefreshTests]::Run([IO.Path]::Combine([IO.Path]::GetTempPath(), [guid]::NewGuid().ToString() + '.sdf'))
Write-Output 'Native cursor refresh passed.'

Add-Type -Path "$PSScriptRoot/IndexAggregateTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[IndexAggregateTests]::Run([IO.Path]::Combine([IO.Path]::GetTempPath(), [guid]::NewGuid().ToString() + '.sdf'))
Add-Type -Path "$PSScriptRoot/SliceFilterTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[SliceFilterTests]::Run()
Add-Type -Path "$PSScriptRoot/AggregateTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[AggregateTests]::Run("Data Source=$Database")
Add-Type -Path "$PSScriptRoot/PagingTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[PagingTests]::Run("Data Source=$Database")
Add-Type -Path "$PSScriptRoot/ScalarTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ScalarTests]::Run("Data Source=$Database")
Add-Type -Path "$PSScriptRoot/WideWriteTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[WideWriteTests]::Run("Data Source=$Database")
Add-Type -Path @("$PSScriptRoot/FloatingMoneyWriteTests.cs", "$PSScriptRoot/FloatingMoneyParameterTests.cs") -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[FloatingMoneyWriteTests]::Run("Data Source=$Database")
Add-Type -Path @("$PSScriptRoot/MoneyColumnWriteTests.cs", "$PSScriptRoot/MoneyFloatingTests.cs") -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[MoneyColumnWriteTests]::Run("Data Source=$Database")
[MoneyFloatingTests]::Run("Data Source=$Database")
[FloatingMoneyParameterTests]::Run("Data Source=$Database")
Add-Type -Path "$PSScriptRoot/WideNumericArgumentTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[WideNumericArgumentTests]::Run("Data Source=$Database", "$PSScriptRoot/SqlCe4.numeric-float")
Add-Type -Path "$PSScriptRoot/ArithmeticTests.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', (Resolve-Path $Provider).Path)
[ArithmeticTests]::Run("Data Source=$Database")
Write-Output 'Native grouped aggregates passed.'

Add-Type -Path "$PSScriptRoot/ReferenceActionTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[ReferenceActionTests]::Exercise("$Database.refs.sdf", 2)
[ReferenceActionTests]::Create("$Database.native-refs.sdf")
[ReferenceActionTests]::Exercise("$Database.native-refs.sdf", 1)
Write-Output 'Native foreign key actions passed.'

Add-Type -Path "$PSScriptRoot/TrackingTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
$trackingCs = "Data Source=$Database.tracking.sdf"
Copy-Item -LiteralPath "$PSScriptRoot/Fixtures/LegacyTracking.sdf" -Destination "$Database.tracking-upgrade-native.sdf"
[TrackingTests]::Upgrade("Data Source=$Database.tracking-upgrade-native.sdf")
[TrackingTests]::CheckUpgrade("Data Source=$Database.tracking-upgrade.sdf")
[TrackingTests]::Create($trackingCs)
[TrackingTests]::ChangeSchema("Data Source=$Database.tracking-altered-native.sdf")
[TrackingTests]::CheckSchema("Data Source=$Database.tracking-managed.sdf.altered.sdf")
[TrackingTests]::CheckTracked($trackingCs)
[TrackingTests]::VerifyChanges("Data Source=$Database.tracking-managed.sdf")
Copy-Item -LiteralPath "$Database.tracking.sdf" -Destination "$Database.tracking-native.sdf"
[TrackingTests]::Write("Data Source=$Database.tracking-native.sdf")
Write-Output 'Native change tracking metadata, context and tombstones passed.'

Add-Type -Path "$PSScriptRoot/CaseSensitiveTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[CaseSensitiveTests]::Verify("Data Source=$Database.case-managed.sdf")
[CaseSensitiveTests]::Create("Data Source=$Database.case-native.sdf")
[CaseSensitiveTests]::Compact("Data Source=$Database.case-native.sdf")
Add-Type -Path "$PSScriptRoot/TypedIndexTests.cs" -ReferencedAssemblies @(
    (Resolve-Path $Provider).Path, 'System.Data.dll', 'System.Xml.dll')
[TypedIndexTests]::CheckUpgrade("Data Source=$Database.greek.sdf", 2, $true)
foreach ($lcid in [TypedIndexTests]::Locales) {
    [TypedIndexTests]::CheckLocalized("Data Source=$Database.managed-$lcid.sdf", $lcid)
    [TypedIndexTests]::CreateLocalized("Data Source=$Database.native-$lcid.sdf", $lcid)
}
[TypedIndexTests]::CreateLocalized("Data Source=$Database.localized.sdf", 1033)
[TypedIndexTests]::CheckLocalized("Data Source=$Database.latin.sdf")
[TypedIndexTests]::CheckLocalized("Data Source=$Database.localized.sdf")
[TypedIndexTests]::Check("Data Source=$Database.typed-managed.sdf")
[TypedIndexTests]::Create("Data Source=$Database.typed-native.sdf")
Write-Output 'Native typed index seeks and GUID order passed.'

foreach ($suffix in '.pointer.sdf', '.key.sdf') {
    $damaged = New-Object System.Data.SqlServerCe.SqlCeEngine "Data Source=$Database$suffix"
    try {
        if (!$damaged.Verify() -or $damaged.Verify([System.Data.SqlServerCe.VerifyOption]::Enhanced)) {
            throw "Unexpected native verification result for $suffix"
        }
    }
    finally { $damaged.Dispose() }
}
Write-Output 'Native default and enhanced verification distinguished logical index damage.'
