#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Provider,
    [switch]$Memory,
    [switch]$Commits,
    [switch]$Features,
    [switch]$Transactions,
    [switch]$Queries,
    [switch]$Ranges,
    [ValidateRange(5000,1000000)][int[]]$Sizes = @(5000,50000,100000,1000000)
)
$ErrorActionPreference = 'Stop'
if ($Ranges -and ($Memory -or $Features -or $Transactions -or $Commits -or $Queries -or $PSBoundParameters.ContainsKey('Sizes'))) {
    throw 'Run -Ranges separately. It uses a fixed million-row dataset.'
}
if ($Queries -and ($Memory -or $Features -or $Transactions -or $Commits -or $PSBoundParameters.ContainsKey('Sizes'))) {
    throw 'Run -Queries separately. It uses a fixed 100,000-row dataset.'
}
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
    & $compiler /nologo /define:NATIVE /optimize+ /platform:x86 "/out:$native/Providers.exe" "/reference:$original" "$project\Program.cs" "$project\FeatureProbe.cs" "$project\MemoryProbe.cs" "$project\CommitProbe.cs" "$project\QueryProbe.cs" | Out-Host
    if ($LASTEXITCODE) { throw 'CE 4 benchmark compilation failed.' }
    dotnet build $project -c Release -r win-x86 | Out-Host
    if ($LASTEXITCODE) { throw 'Modern benchmark compilation failed.' }

    if ($Ranges) {
        $modern = "$project/bin/Release/net10.0/win-x86/Providers.exe"
        $seed = "$root/Managed.sdf"
        foreach ($name in 'Managed','Microsoft.Data.Sqlite','System.Data.SQLite') {
            $file = if ($name -eq 'Managed') { $seed } else { "$root/$name.db" }
            & $modern $name 1000000 $file --create-commit-seed | Out-Host
            if ($LASTEXITCODE) { throw "Cannot create range seed for $name." }
        }
        $modes = 'Managed','Microsoft.Data.Sqlite','Exclusive','CE4','Safe','System.Data.SQLite'
        'Round,Mode,Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes'
        foreach ($round in 0..2) {
            foreach ($slot in 0..5) {
                $mode = $modes[($slot + 2 * $round) % 6]
                $exe = if ($mode -eq 'CE4') { "$native/Providers.exe" } else { $modern }
                $name = if ($mode -in 'Exclusive','Safe') { 'Managed' } else { $mode }
                $file = if ($name -in 'Managed','CE4') { $seed } else { "$root/$name.db" }
                $options = @()
                if ($mode -eq 'Exclusive') { $options += '--shadow' }
                if ($mode -eq 'Safe') { $options += '--safe' }
                $lines = @(& $exe $name 1000000 $file --ranges-from @options)
                if ($LASTEXITCODE -or $lines.Count -ne 405) { throw "Incomplete range run for $mode." }
                foreach ($line in $lines[1..404]) { "$($round + 1),$mode,$line" }
            }
        }
        return
    }

    if ($Queries) {
        $cases = [ordered]@{}
        $modes = 'CE4','Microsoft.Data.Sqlite','System.Data.SQLite','Managed','Exclusive','Safe'
        # Rotate the first provider to distribute changes in system load.
        foreach ($slot in 0..17) {
            $round = [math]::Floor($slot / 6)
            $mode = $modes[($slot + 2 * $round) % 6]
            $exe = if ($mode -eq 'CE4') { "$native/Providers.exe" } else { "$project/bin/Release/net10.0/win-x86/Providers.exe" }
            $name = if ($mode -in 'Exclusive','Safe') { 'Managed' } else { $mode }
            $file = if ($name -in 'CE4','Managed') { "$root/items.sdf" } else { "$root/items.db" }
            $arguments = @($name, '--queries', $file)
            if ($mode -eq 'Exclusive') { $arguments += '--shadow' }
            if ($mode -eq 'Safe') { $arguments += '--safe' }
            Write-Host "Checking queries for $mode, round $($round + 1)"
            $lines = @(& $exe @arguments)
            if ($LASTEXITCODE -or $lines.Count -ne 15) { throw "Incomplete query run for $mode." }
            foreach ($line in $lines) {
                $fields = $line.Split('|')
                $key = $fields[0]
                if ($fields.Count -ne 6) { throw "Invalid samples for $mode $key." }
                if ($slot -eq 0) {
                    $cases.Add($key, [ordered]@{ sql=$fields[2]; expected=[int]$fields[1]; ms=[ordered]@{} })
                }
                $case = $cases[$key]
                if ($case.sql -cne $fields[2] -or $case.expected -ne [int]$fields[1]) { throw "Query mismatch for $key." }
                if ($round -eq 0) { $case.ms.Add($mode, @()) }
                if ($case.ms[$mode].Count -ne 3 * $round) { throw "Duplicate or missing samples for $mode $key." }
                $case.ms[$mode] += [double[]]$fields[3..5]
            }
        }
        $cases | ConvertTo-Json -Depth 5
        return
    }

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
        # Windows can briefly retain a loaded CE module after the process exits.
        # Preserve the measurements if a temporary file remains locked.
        for ($attempt = 0; $attempt -lt 6; $attempt++) {
            try {
                Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction Stop
                break
            }
            catch {
                if (!(Test-Path -LiteralPath $root)) { break }
                if ($attempt -eq 5) { Write-Warning "Could not remove benchmark directory $root. $_" }
                else { Start-Sleep -Milliseconds (250 * ($attempt + 1)) }
            }
        }
    }
}
