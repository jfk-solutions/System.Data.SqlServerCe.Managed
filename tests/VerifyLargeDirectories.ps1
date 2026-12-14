# Run in a fresh PowerShell 7 process after a Release build.
param(
    [Parameter(Mandatory)][string]$Provider,
    [ValidateSet('Managed','Seed','Verify')][string]$Mode = 'Managed',
    [string]$Database
)

$ErrorActionPreference = 'Stop'
$Provider = (Resolve-Path $Provider).Path
function Invoke-NativeStep($Step) {
    & "$env:WINDIR/SysWOW64/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -File $PSCommandPath `
        -Mode $Step -Provider $Provider -Database $Database
    if ($LASTEXITCODE) { throw "Native $Step failed." }
}

function Add-Rows($Table, $Count, $Size) {
    $q.Parameters.Clear()
    $type = if ($Size -eq 3900) { 'varbinary(3900)' } else { 'image' }
    $q.CommandText = "CREATE TABLE $Table (Id int NOT NULL, Payload $type)"
    $null = $q.ExecuteNonQuery()
    $q.CommandText = "INSERT INTO $Table VALUES(@id,@data)"
    $id = $q.Parameters.Add('@id', [System.Data.SqlDbType]::Int)
    $data = $q.Parameters.Add('@data', $(if ($Size -eq 3900) { [System.Data.SqlDbType]::VarBinary } else { [System.Data.SqlDbType]::Image }))
    $bytes = [byte[]]::new($Size)
    $bytes[0] = 91
    $data.Value = $bytes
    $tx = $c.BeginTransaction()
    try {
        $q.Transaction = $tx
        for ($i = 0; $i -lt $Count; $i++) {
            $id.Value = $i
            $null = $q.ExecuteNonQuery()
        }
        $tx.Commit([System.Data.SqlServerCe.CommitMode]::Immediate)
    } finally {
        $tx.Dispose()
        $q.Transaction = $null
        $q.Parameters.Clear()
    }
}

function Test-Rows($Table, $Count, $Size, $Changed) {
    $q.CommandText = "SELECT Id, Payload FROM $Table"
    $reader = $q.ExecuteReader()
    $ids = [Collections.Generic.HashSet[int]]::new()
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $expected = [byte[]]::new($Size)
        $expected[0] = 91
        $original = [Convert]::ToBase64String($hash.ComputeHash($expected))
        $expected[0] = 42
        $updated = [Convert]::ToBase64String($hash.ComputeHash($expected))
        while ($reader.Read()) {
            $id = $reader.GetInt32(0)
            if (!$ids.Add($id) -or $id -lt 0 -or $id -ge $Count) { throw "Invalid key in $Table" }
            $want = if ($Changed -and $id -eq 0) { $updated } else { $original }
            if ([Convert]::ToBase64String($hash.ComputeHash($reader.GetValue(1))) -cne $want) {
                throw "Payload mismatch in $Table at $id"
            }
        }
        if ($ids.Count -ne $Count) { throw "Missing rows in $Table" }
    } finally {
        $hash.Dispose()
        $reader.Dispose()
    }
}

if ($Mode -eq 'Managed') {
    $Database = Join-Path ([IO.Path]::GetTempPath()) "directories-$([guid]::NewGuid()).sdf"
    Add-Type -Path "$PSScriptRoot/../src/bin/Release/net8.0/System.Data.SqlServerCe.dll"
    Invoke-NativeStep Seed
} else {
    Add-Type -Path $Provider
}
$cs = "Data Source=$Database;Max Database Size=512"
$engine = [System.Data.SqlServerCe.SqlCeEngine]::new($cs)
try {
    if ($Mode -eq 'Seed') { $engine.CreateDatabase() }
    elseif (!$engine.Verify([System.Data.SqlServerCe.VerifyOption]::Enhanced)) { throw "$Mode verification failed" }
} finally { $engine.Dispose() }

$c = [System.Data.SqlServerCe.SqlCeConnection]::new($cs)
try {
    if ($Mode -eq 'Managed') {
        $baseline = [GC]::GetTotalMemory($true)
        $before = [GC]::GetAllocatedBytesForCurrentThread()
    }
    $c.Open()
    if ($Mode -eq 'Managed') {
        $allocated = [GC]::GetAllocatedBytesForCurrentThread() - $before
        $length = (Get-Item -LiteralPath $Database).Length
        $retained = [GC]::GetTotalMemory($true) - $baseline
        Write-Output "Opening $length bytes allocated $allocated bytes and retained $retained bytes."
        if ($retained -gt 64MB) { throw 'Opening pinned too many extents.' }
        # The file already contains 135 MiB of payloads. Allocating a second
        # buffer for every image page would exceed this metadata allowance.
        if ($allocated -gt $length + 64MB) { throw 'Excessive allocations opening large values.' }
    }
    $q = $c.CreateCommand()
    # The first directory spans two ranges. The next starts in range two.
    foreach ($table in 'Payloads','LaterValues','WideRows') {
        $count = switch ($table) { Payloads {132} LaterValues {3} WideRows {33000} }
        $size = if ($table -eq 'WideRows') { 3900 } else { 1MB }
        if ($Mode -eq 'Seed') {
            Add-Rows $table $count $size
            continue
        }
        Test-Rows $table $count $size ($Mode -eq 'Verify')
        if ($Mode -eq 'Managed') {
            $q.CommandText = "UPDATE $table SET Payload=@data WHERE Id=0"
            $bytes = [byte[]]::new($size)
            $bytes[0] = 42
            $null = $q.Parameters.AddWithValue('@data', $bytes)
            if ($q.ExecuteNonQuery() -ne 1) { throw "Update failed in $table" }
            $q.Parameters.Clear()
        }
    }
    if ($Mode -eq 'Managed') { Add-Rows NewValues 3 1MB }
    if ($Mode -eq 'Verify') { Test-Rows NewValues 3 1MB $false }
} finally { $c.Dispose() }

if ($Mode -eq 'Managed') {
    Invoke-NativeStep Verify
    Remove-Item -LiteralPath $Database
    Write-Output 'Native and managed directory checks passed.'
}
