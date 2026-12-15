param(
    [Parameter(Mandatory)][string]$Provider,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$exe = "$PSScriptRoot/Providers/bin/Release/net10.0/win-x86/Providers.exe"
$d = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$seed = Join-Path $d ("seed-" + [guid]::NewGuid() + ".sdf")
function Invoke-ManagedProbe([string]$Path, [string[]]$Options) {
    & $exe Managed 1000000 $Path @Options
    if ($LASTEXITCODE) { throw "Probe failed with $Options" }
}

$timings = 'Provider,Rows,Run,Workload,Milliseconds'
$timings | Set-Content "$d/shadow-x86.csv" -Encoding ascii
foreach ($size in 5000, 50000, 100000, 1000000) {
    $samples = & $exe Managed $size $d --shadow
    if ($LASTEXITCODE -or $samples.Count -ne 27) { throw "Incomplete exclusive run with $size rows." }
    $samples | Add-Content "$d/shadow-x86.csv" -Encoding ascii
}
"BufferKiB,$timings" | Set-Content "$d/cache-x86.csv" -Encoding ascii
foreach ($size in 65536, 4096) {
    Invoke-ManagedProbe $d @('--buffer-kib', $size) |
        ForEach-Object { "$size,$_" } | Add-Content "$d/cache-x86.csv" -Encoding ascii
}
Invoke-ManagedProbe $d @('--retained') | Set-Content "$d/retained-x86.csv" -Encoding ascii
Invoke-ManagedProbe $d @('--commits','--shadow') | Set-Content "$d/exclusive-x86.csv" -Encoding ascii
try {
    Invoke-ManagedProbe $seed @('--create-commit-seed')
    $file = [IO.File]::OpenWrite($seed)
    try { $file.SetLength($file.Length + 256KB); $file.Flush($true) } finally { $file.Dispose() }
    foreach ($mode in 'point','batch') {
        foreach ($policy in 'default','exclusive') {
            $options = @("--$mode-close-from",$seed)
            if ($policy -eq 'exclusive') { $options += '--shadow' }
            Invoke-ManagedProbe $d $options | Set-Content "$d/$mode-$policy.csv" -Encoding ascii
        }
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
