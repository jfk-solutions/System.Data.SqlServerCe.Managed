param(
    [Parameter(Mandatory=$true)][string]$Provider,
    [Parameter(Mandatory=$true)][string]$Database
)

$ErrorActionPreference = 'Stop'
# Run in Windows PowerShell with the same architecture as the reference provider.
Add-Type -Path (Resolve-Path $Provider).Path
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
    $command.CommandText = "SELECT Name, Extra FROM Items WHERE Id = 2"
    $reader = $command.ExecuteReader()
    if (!$reader.Read() -or $reader.GetString(0) -cne ([string][char]0x754c * 3500) -or
        $reader.GetString(1) -cne 'tail') { throw "Native read of wide record failed." }
    $reader.Dispose()
    $command.CommandText = "SELECT COUNT(*) FROM Items WHERE Id = 1"
    if ($command.ExecuteScalar() -ne 2) { throw "Original wide rows missing." }
    Write-Output "Managed spanning record passed native verification."
}
finally {
    $connection.Dispose()
    $engine.Dispose()
}
