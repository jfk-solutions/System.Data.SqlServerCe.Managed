param(
    [Parameter(Mandatory=$true)][string]$Provider,
    [string[]]$Hosts = @("dotnet"),
    [switch]$Bulk
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ("ce-workload-" + [guid]::NewGuid())
$native = Join-Path $root "native"
$managed = Join-Path $root "managed"
$seed = Join-Path $root "seed.sdf"
$original = (Resolve-Path $Provider).Path

function Measure-Provider([string]$Label, [string]$Executable, [string[]]$Arguments) {
    $samples = [ordered]@{}
    $run = 0
    & $Executable @Arguments | ForEach-Object {
        $name, $count, $ms = $_.Split(',')
        if ($name -eq "Run") { $run = [int]$count }
        elseif ($run -gt 0) {
            $key = "$name ($count)"
            if (!$samples.Contains($key)) { $samples[$key] = @() }
            $samples[$key] += [double]::Parse($ms, [CultureInfo]::InvariantCulture)
        }
    }
    if ($LASTEXITCODE) { throw "$Label failed" }
    foreach ($key in $samples.Keys) {
        $values = $samples[$key] | Sort-Object
        if ($values.Count -ne 3) { throw "Missing samples for $key" }
        [pscustomobject]@{ Provider=$Label; Workload=$key; MedianMs=$values[1]; MinMs=$values[0]; MaxMs=$values[2] }
    }
}

try {
    New-Item -ItemType Directory -Path $native,$managed | Out-Null
    Copy-Item (Join-Path (Split-Path $original) "*") $native -Recurse
    $compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
    & $compiler /nologo /optimize+ /target:exe /platform:anycpu "/reference:$original" "/out:$native\Workload.exe" "$PSScriptRoot\Workload.cs"
    if ($LASTEXITCODE) { throw "Framework compilation failed" }
    Copy-Item "$native\Workload.exe" $managed
    Copy-Item "$PSScriptRoot/../src/bin/Release/net8.0/System.Data.SqlServerCe.dll" $managed
    '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' |
        Set-Content -Encoding ascii "$managed/Workload.runtimeconfig.json"
    $ps86 = "$env:WINDIR/SysWOW64/WindowsPowerShell/v1.0/powershell.exe"
    @'
param($mode,$path)
$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot/System.Data.SqlServerCe.dll"
[void][Reflection.Assembly]::LoadFrom("$PSScriptRoot/Workload.exe")
[Workload]::Main([string[]]@($mode,$path))
'@ | Set-Content "$native/run.ps1"
    & $ps86 -NoProfile -File "$native/run.ps1" create $seed
    if ($LASTEXITCODE) { throw "Native fixture creation failed" }
    $suffix = if ($Bulk) { "-bulk" } else { "" }
    Measure-Provider "CE4" $ps86 @("-NoProfile","-File","$native/run.ps1","native$suffix",$seed)
    foreach ($runtime in $Hosts) {
        Measure-Provider $runtime $runtime @("$managed/Workload.exe","managed$suffix",$seed)
    }
}
finally {
    if ((Split-Path $root -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Split-Path $root -Leaf) -match '^ce-workload-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
