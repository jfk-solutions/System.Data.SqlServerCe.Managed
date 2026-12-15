param(
    [Parameter(Mandatory)][string]$Provider,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$exe = "$PSScriptRoot/Providers/bin/Release/net10.0/win-x86/Providers.exe"
$d = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$seed = Join-Path $d ("seed-" + [guid]::NewGuid() + ".sdf")
function Invoke-ManagedProbe([string]$Path, [string[]]$Options, [int]$Rows = 1000000) {
    & $exe Managed $Rows $Path @Options
    if ($LASTEXITCODE) { throw "Probe failed with $Options" }
}

$timings = 'Provider,Rows,Run,Workload,Milliseconds'
$memory = 'Provider,Rows,Run,Workload,CallerAllocated,RuntimeAllocatedEstimate,PrivateStart,PrivatePeak,PrivateEnd,WorkingStart,WorkingPeak,WorkingEnd,Samples,DefaultHeapStart,DefaultHeapEnd,SqliteHeapPeak'
foreach ($policy in 'shadow','safe') {
    foreach ($measure in 'time','memory') {
        $options = @("--$policy")
        $file = "$d/$policy-x86.csv"
        $header = $timings
        if ($measure -eq 'memory') {
            $options = @('--memory', "--$policy")
            $file = "$d/$policy-memory-x86.csv"
            $header = $memory
        }
        $header | Set-Content $file -Encoding ascii
        foreach ($size in 5000, 50000, 100000, 1000000) {
            $samples = & $exe Managed $size $d @options
            if ($LASTEXITCODE -or $samples.Count -ne 27) { throw "Incomplete $policy $measure run with $size rows." }
            $samples | Add-Content $file -Encoding ascii
        }
    }
}
"BufferKiB,$timings" | Set-Content "$d/cache-x86.csv" -Encoding ascii
foreach ($size in 65536, 4096) {
    Invoke-ManagedProbe $d @('--buffer-kib', $size) |
        ForEach-Object { "$size,$_" } | Add-Content "$d/cache-x86.csv" -Encoding ascii
}
Invoke-ManagedProbe $d @('--retained') | Set-Content "$d/retained-x86.csv" -Encoding ascii
Invoke-ManagedProbe $d @('--commits','--safe') | Set-Content "$d/safe-commits.csv" -Encoding ascii
Invoke-ManagedProbe $d @('--commits','--shadow') | Set-Content "$d/exclusive-x86.csv" -Encoding ascii
try {
    Invoke-ManagedProbe $seed @('--create-commit-seed')
    $file = [IO.File]::OpenWrite($seed)
    try { $file.SetLength($file.Length + 256KB); $file.Flush($true) } finally { $file.Dispose() }
    foreach ($mode in 'point','batch','append','append-tx') {
        foreach ($policy in 'default','exclusive','safe') {
            $options = @("--$mode-close-from",$seed)
            if ($policy -eq 'safe') { $options += '--safe' }
            if ($policy -eq 'exclusive') { $options += '--shadow' }
            Invoke-ManagedProbe $d $options | Set-Content "$d/$mode-$policy.csv" -Encoding ascii
        }
    }
} finally {
    if (Test-Path -LiteralPath $seed) { Remove-Item -LiteralPath $seed }
}
try {
    Invoke-ManagedProbe $seed @('--create-commit-seed') 2000000
    foreach ($policy in 'default','exclusive','safe') {
        $options = @('--opens-from',$seed)
        if ($policy -eq 'safe') { $options += '--safe' }
        if ($policy -eq 'exclusive') { $options += '--shadow' }
        Invoke-ManagedProbe $d $options 2000000 | Set-Content "$d/open-large-$policy.csv" -Encoding ascii
    }
} finally {
    if (Test-Path -LiteralPath $seed) { Remove-Item -LiteralPath $seed }
}
& {
    & "$PSScriptRoot/Compare.ps1" -Provider $Provider
    & "$PSScriptRoot/Compare.ps1" -Provider $Provider -Bulk
} | Select-Object @{n='Provider';e={if ($_.Provider -eq 'CE4') {'Microsoft CE 4'} else {'Managed'}}},Workload,
    @{n="MedianMs";e={$_.MedianMs.ToString([cultureinfo]::InvariantCulture)}},
    @{n="MinMs";e={$_.MinMs.ToString([cultureinfo]::InvariantCulture)}},
    @{n="MaxMs";e={$_.MaxMs.ToString([cultureinfo]::InvariantCulture)}} |
    Export-Csv "$d/benchmark-arm64.csv" -UseQuotes AsNeeded -Encoding ascii
