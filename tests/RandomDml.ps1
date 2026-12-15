#Requires -Version 7.0
# After a Release build, use the x86 CE 4 provider alongside its native DLLs.
param(
    [Parameter(Mandatory)][string]$Provider,
    [ValidateRange(1,4294967295)][uint32]$Seed = 7729,
    [ValidateRange(1,1000000)][int]$Operations = 3000
)
$ErrorActionPreference = 'Stop'
$original = (Resolve-Path $Provider).Path
$managed = (Resolve-Path "$PSScriptRoot/../src/bin/Release/net8.0/System.Data.SqlServerCe.dll").Path
$work = [IO.Directory]::CreateTempSubdirectory('ce-random-dml-')
try {
    $root = $work.FullName
    $native = $work.CreateSubdirectory('native').FullName
    Copy-Item (Join-Path (Split-Path $original) '*') $native -Recurse
    $compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
    & $compiler /nologo /target:exe /platform:anycpu /define:RANDOM_DML "/reference:$original" "/out:$root/Client.exe" "$PSScriptRoot\RandomDml.cs"
    if ($LASTEXITCODE) { throw 'Client compilation failed.' }
    Copy-Item "$root/Client.exe" $native
    'class Host { static void Main(string[] args) { RandomDml.Main(args); } }' | Set-Content "$native\Host.cs" -Encoding ascii
    & $compiler /nologo /target:exe /platform:x86 "/reference:$native/Client.exe" "/out:$native/Host.exe" "$native\Host.cs"
    if ($LASTEXITCODE) { throw 'x86 host compilation failed.' }
    Copy-Item $managed $root
    '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' |
        Set-Content "$root/Client.runtimeconfig.json" -Encoding ascii

    Write-Host "Replaying $Operations operations with seed $Seed."
    & "$native/Host.exe" "$root/native.sdf" $Seed $Operations > "$root/native.txt"
    if ($LASTEXITCODE) { throw 'Native replay failed.' }
    & dotnet "$root/Client.exe" "$root/managed.sdf" $Seed $Operations > "$root/managed.txt"
    if ($LASTEXITCODE) { throw 'Managed replay failed.' }
    $expected = Get-Content "$root/native.txt"
    $actual = Get-Content "$root/managed.txt"
    for ($i = 0; $i -lt [Math]::Max($expected.Count, $actual.Count); ++$i) {
        if ($expected[$i] -cne $actual[$i]) {
            throw "First difference at line $($i+1) after '$($expected[$i-1])'. Expected '$($expected[$i])', got '$($actual[$i])'."
        }
    }

    $fromManaged = & "$native/Host.exe" "$root/managed.sdf"
    if ($LASTEXITCODE -or $fromManaged -cne $expected[-1]) { throw 'CE 4 failed to reopen managed output.' }
    $fromNative = & dotnet "$root/Client.exe" "$root/native.sdf"
    if ($LASTEXITCODE -or $fromNative -cne $expected[-1]) { throw 'Managed failed to reopen CE 4 output.' }
    Write-Host "Matched $($expected.Count) observations and both cross-provider reopens. $($expected[-1])"
}
finally {
    if ($work.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $work.Name.StartsWith('ce-random-dml-')) {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
