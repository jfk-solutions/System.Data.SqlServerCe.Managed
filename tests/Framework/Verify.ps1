param([Parameter(Mandatory=$true)][string]$Provider)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ("ce-framework-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
    $original = (Resolve-Path $Provider).Path
    & $compiler /nologo /target:exe /platform:anycpu /reference:System.Transactions.dll "/reference:$original" "/out:$root\Client.exe" "$PSScriptRoot\Client.cs" "$PSScriptRoot/../ReplicationTests.cs"
    if ($LASTEXITCODE) { throw "Framework compilation failed." }
    Copy-Item "$PSScriptRoot/../../src/bin/Release/net8.0/System.Data.SqlServerCe.dll" $root
    Copy-Item "$PSScriptRoot/../Fixtures/Legacy.sdf" $root
    '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' |
        Set-Content -Encoding ascii "$root/Client.runtimeconfig.json"
    & dotnet "$root\Client.exe" "$root/Legacy.sdf" "$root/Created.sdf"
    if ($LASTEXITCODE) { throw "Precompiled client failed." }
}
finally {
    if ((Split-Path $root -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Split-Path $root -Leaf) -match '^ce-framework-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
