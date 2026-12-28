# Run in PowerShell 7. Only the native helper runs under Windows PowerShell x86.
param(
    [string]$Provider,
    [switch]$RoundTrip,
    [int[]]$Sample,
    [string]$CacheDirectory,
    [switch]$ContinueOnError,
    [switch]$NoBuild,
    [string]$NativeCopy,
    [string]$Changed,
    [switch]$Initialize
)
$ErrorActionPreference = 'Stop'
if ($NativeCopy) {
    [Reflection.Assembly]::LoadFrom($Provider) | Out-Null
    Add-Type -Path "$PSScriptRoot/PublicSample.cs" -ReferencedAssemblies @($Provider, 'System.Data.dll', 'System.Xml.dll')
    if ($Initialize) {
        # Only the disposable input copy is initialized. Both providers scan the same bytes.
        $settings = New-Object System.Data.SqlServerCe.SqlCeConnectionStringBuilder
        $settings.DataSource = $NativeCopy
        $connection = New-Object System.Data.SqlServerCe.SqlCeConnection($settings.ConnectionString)
        try { $connection.Open() }
        finally { $connection.Dispose() }
    }
    if ($Changed) { [PublicSample]::Restore($NativeCopy, $Changed) }
    else { [PublicSample]::Scan($NativeCopy) }
    return
}

if ($RoundTrip -and !$Provider) { throw 'RoundTrip requires the Microsoft CE 4 provider.' }
$manifest = Import-Csv "$PSScriptRoot/PublicSamples.csv"
if ($manifest.Count -ne 32 -or ($manifest.SHA256 | Sort-Object -Unique).Count -ne $manifest.Count) {
    throw 'Expected 32 distinct public samples.'
}
if ($Sample) {
    foreach ($id in $Sample) {
        if ($manifest.Id -notcontains "$id") { throw "Unknown sample $id" }
    }
    $manifest = $manifest | Where-Object { [int]$_.Id -in $Sample }
}
if ($Provider) {
    $Provider = (Resolve-Path -LiteralPath $Provider).Path
    $host86 = "$env:WINDIR/SysWOW64/WindowsPowerShell/v1.0/powershell.exe"
}
elseif ($manifest.Initialize -contains 'yes') {
    if ($Sample) { throw 'Selected samples require -Provider for native initialization.' }
    $manifest = $manifest | Where-Object Initialize -eq 'no'
    Write-Warning 'Skipping samples that require native initialization. Supply -Provider on Windows to include them.'
}
if ($CacheDirectory) {
    $CacheDirectory = [IO.Directory]::CreateDirectory($CacheDirectory).FullName
}
if (!$NoBuild) {
    dotnet build "$PSScriptRoot/InteropTests.csproj" -c Release
    if ($LASTEXITCODE) { throw 'Managed client compilation failed.' }
}
$client = "$PSScriptRoot/bin/Release/net8.0/InteropTests.dll"
$failed = @()
$passed = 0
foreach ($entry in $manifest) {
    $file = [IO.Path]::Combine([IO.Path]::GetTempPath(), [guid]::NewGuid().ToString() + '.sdf')
    $copy = "$file.write.sdf"
    $name = "[$($entry.Id)] $($entry.Url.Split('/')[-1])"
    $expected = "$($entry.Tables) $($entry.Rows) $($entry.ScanSHA256)"
    try {
        $cached = "$CacheDirectory/$($entry.SHA256).sdf"
        if ($CacheDirectory -and (Test-Path -LiteralPath $cached)) {
            [IO.File]::Copy($cached, $file)
        }
        else {
            # Allow the public host to recover from transient connection limits.
            Invoke-WebRequest $entry.Url -OutFile $file -MaximumRetryCount 5 -RetryIntervalSec 10
        }
        if ((Get-Item -LiteralPath $file).Length -ne $entry.Bytes -or (Get-FileHash -LiteralPath $file).Hash -cne $entry.SHA256) {
            throw 'Unexpected file size or SHA-256.'
        }
        if ($CacheDirectory -and !(Test-Path -LiteralPath $cached)) { [IO.File]::Copy($file, $cached) }
        $inputHash = $entry.SHA256
        if ($Provider) {
            $native = @('-NoProfile', '-File', $PSCommandPath, '-Provider', $Provider)
            $prepare = if ($entry.Initialize -eq 'yes') { '-Initialize' }
            $reference = & $host86 @native -NativeCopy $file $prepare
            if ($LASTEXITCODE -or $reference -cne $expected) { throw "Unexpected native scan ($reference)" }
            if ($prepare) { $inputHash = (Get-FileHash -LiteralPath $file).Hash }
        }
        $actual = dotnet $client --sample $file
        if ($LASTEXITCODE -or $actual -cne $expected) { throw "Unexpected managed scan ($actual)" }
        if ($RoundTrip) {
            $changed = dotnet $client --sample-write $file $copy
            if ($LASTEXITCODE -or !$changed -or $changed -eq $actual) { throw 'Managed write failed.' }
            $counts = $changed.Split(' ')
            if ([int]$counts[0] -ne ([int]$entry.Tables + 1) -or [long]$counts[1] -le [long]$entry.Rows) {
                throw "Missing helper table or row after managed commit ($changed)"
            }
            $restored = & $host86 @native -NativeCopy $copy -Changed $changed
            if ($LASTEXITCODE -or $restored -cne $expected) { throw "Native restore failed ($restored)" }
            $final = dotnet $client --sample $copy
            if ($LASTEXITCODE -or $final -cne $expected) { throw "Managed reopen failed ($final)" }
        }
        if ((Get-FileHash -LiteralPath $file).Hash -cne $inputHash) { throw 'Scan or write changed the input file.' }
        Write-Host "$name $actual"
        $passed++
    }
    catch {
        if (!$ContinueOnError) { throw "$name $_" }
        Write-Warning "$name $_"
        $failed += $entry.Id
    }
    finally {
        [IO.File]::Delete($copy)
        [IO.File]::Delete($file)
    }
}
if ($failed) { throw "$passed samples passed. Failed sample IDs: $($failed -join ', ')" }
Write-Host "$passed samples passed."
