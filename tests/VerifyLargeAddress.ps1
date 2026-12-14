# Run in a fresh PowerShell 7 process on Windows with at least 9 GiB free.
param([Parameter(Mandatory)][string]$Provider)

$ErrorActionPreference = 'Stop'
$Provider = (Resolve-Path $Provider).Path
$Database = Join-Path ([IO.Path]::GetTempPath()) "high-$([guid]::NewGuid()).sdf"
dotnet run -c Release --project "$PSScriptRoot/InteropTests.csproj" -- --large-address $Database
if ($LASTEXITCODE) { throw 'Managed address check failed.' }

try {
    $native = {
        param($Provider, $Database)
        $ErrorActionPreference = 'Stop'
        Add-Type -Path $Provider
        $cs = "Data Source=$Database;Max Database Size=4091"
        $e = [System.Data.SqlServerCe.SqlCeEngine]::new($cs)
        try {
            if (!$e.Verify([System.Data.SqlServerCe.VerifyOption]::Enhanced)) { throw "Native verify failed" }
        } finally { $e.Dispose() }
        $c = [System.Data.SqlServerCe.SqlCeConnection]::new($cs)
        try {
            $c.Open()
            $q = $c.CreateCommand()
            $q.CommandText = "SELECT Qty FROM Items WHERE Id=42"
            if ($q.ExecuteScalar() -ne 14) { throw "Native read failed" }
            $q.CommandText = "UPDATE Items SET Qty=15 WHERE Id=42"
            if ($q.ExecuteNonQuery() -ne 1) { throw "Native update failed" }
        } finally { $c.Dispose() }
        Write-Output 'Native large file verification, read and update passed.'
    }
    & "$env:WINDIR/SysWOW64/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -Command $native -Args $Provider,$Database
    if ($LASTEXITCODE) { throw 'Native address check failed.' }

    Add-Type -Path "$PSScriptRoot/../src/bin/Release/net8.0/System.Data.SqlServerCe.dll"
    $c = [System.Data.SqlServerCe.SqlCeConnection]::new("Data Source=$Database;Max Database Size=4091")
    try {
        $c.Open()
        $q = $c.CreateCommand()
        $q.CommandText = 'SELECT Qty FROM Items WHERE Id=42'
        if ($q.ExecuteScalar() -ne 15) { throw 'Managed reopen after native update failed.' }
    } finally { $c.Dispose() }
    Write-Output 'Managed reopen after native modification passed.'
} finally { Remove-Item -LiteralPath $Database }
