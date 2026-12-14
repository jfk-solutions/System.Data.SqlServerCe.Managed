#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Provider,
    [switch]$Memory,
    [switch]$Commits,
    [switch]$Features,
    [switch]$Transactions,
    [ValidateRange(5000,1000000)][int[]]$Sizes = @(5000,50000,100000,1000000)
)
$ErrorActionPreference = 'Stop'
if ($Commits -and ($Memory -or $Features -or $Transactions)) { throw "Run commit measurements separately." }
if ($Memory -and ($Features -or $Transactions)) { throw "Memory runs use the SQL workloads." }
if ($Features -and $Transactions) { throw 'Choose either -Features or -Transactions.' }
$root = Join-Path ([IO.Path]::GetTempPath()) ("ce-providers-" + [guid]::NewGuid())
$native = Join-Path $root 'native'
$project = Join-Path $PSScriptRoot 'Providers'
$original = (Resolve-Path $Provider).Path
$compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
try {
    New-Item -ItemType Directory -Path $native | Out-Null
    Copy-Item (Join-Path (Split-Path $original) '*') $native -Recurse
    & $compiler /nologo /define:NATIVE /optimize+ /platform:x86 "/out:$native/Providers.exe" "/reference:$original" "$project\Program.cs" "$project\FeatureProbe.cs" "$project\MemoryProbe.cs" "$project\CommitProbe.cs" | Out-Host
    if ($LASTEXITCODE) { throw 'CE 4 benchmark compilation failed.' }
    dotnet build $project -c Release -r win-x86 | Out-Host
    if ($LASTEXITCODE) { throw 'Modern benchmark compilation failed.' }

    if ($Features) {
        $bulk = Join-Path $PSScriptRoot 'BulkCopy'
        dotnet build $bulk -c Release -r win-x86 | Out-Host
        if ($LASTEXITCODE) { throw 'Bulk copy feature probe compilation failed.' }
    }
    $results = foreach ($name in 'CE4','Microsoft.Data.Sqlite','System.Data.SQLite','Managed') {
        $exe = if ($name -eq 'CE4') { "$native/Providers.exe" } else { "$project/bin/Release/net10.0/win-x86/Providers.exe" }
        if ($Transactions) {
            & $exe $name --transactions $root
            if ($LASTEXITCODE) { throw "Transaction check failed for $name" }
            continue
        }
        if ($Features) {
            $library = if ($name -eq 'CE4') { "$native/System.Data.SqlServerCe.dll" }
                       else { "$project/bin/Release/net10.0/win-x86/System.Data.SqlServerCe.dll" }
            & "$bulk/bin/Release/net10.0/win-x86/BulkCopy.exe" $name $root ([IO.Path]::GetFullPath($library))
            if ($LASTEXITCODE) { throw "Bulk copy check failed for $name" }
            & $exe $name --features $root
            if ($LASTEXITCODE) { throw "Feature check failed for $name" }
            $extension = if ($name -in 'Managed','CE4') { '.sdf' } else { '.db' }
            $path = Join-Path $root ([guid]::NewGuid().ToString() + $extension)
            $start = [Diagnostics.ProcessStartInfo]::new($exe)
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            foreach ($arg in $name,'--writer',$path) { $start.ArgumentList.Add($arg) }
            $writer = [Diagnostics.Process]::Start($start)
            try {
                $deadline = [DateTime]::UtcNow.AddSeconds(30)
                while (!(Test-Path -LiteralPath "$path.ready")) {
                    if ($writer.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw "Writer did not reach the open transaction for $name" }
                    Start-Sleep -Milliseconds 25
                }
                $writer.Kill()
                $writer.WaitForExit()
            }
            finally {
                if (!$writer.HasExited) { $writer.Kill(); $writer.WaitForExit() }
                $writer.Dispose()
            }
            & $exe $name --reopen $path
            if ($LASTEXITCODE) { throw "Recovery check failed for $name" }
            continue
        }
        foreach ($size in $Sizes) {
            Write-Host "Running $name with $size rows"
            $samples = if ($Commits) { & $exe $name $size $root --commits | Select-Object -Skip 1 }
                       elseif ($Memory) { & $exe $name $size $root --memory } else { & $exe $name $size $root }
            if ($LASTEXITCODE -or $samples.Count -ne 27) { throw "Incomplete run for $name with $size rows." }
            $samples
        }
    }
    if ($Commits) { 'Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes' }
    elseif ($Memory) { 'Provider,Rows,Run,Workload,CallerAllocated,RuntimeAllocatedEstimate,PrivateStart,PrivatePeak,PrivateEnd,WorkingStart,WorkingPeak,WorkingEnd,Samples,DefaultHeapStart,DefaultHeapEnd,SqliteHeapPeak' }
    elseif ($Transactions) { 'Provider,Requested,Reported,PeerUpdate,PeerInsert,PeerOtherUpdate' }
    elseif ($Features) { 'Provider,Feature,Outcome' } else { 'Provider,Rows,Run,Workload,Milliseconds' }
    $results
}
finally {
    if ((Split-Path $root -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Split-Path $root -Leaf) -match '^ce-providers-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
