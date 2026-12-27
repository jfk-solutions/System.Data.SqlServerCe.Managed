param(
    [Parameter(Mandatory, ParameterSetName='Compile')][string]$Provider,
    [Parameter(ParameterSetName='Compile')][string]$ExportClients,
    [Parameter(Mandatory, ParameterSetName='Run')][string]$Clients
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ("ce-framework-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $files = 'Client.exe', 'ReferenceProbe.exe', 'ClientReferences.dll', 'tokens.txt'
    if ($Clients) {
        foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $Clients $file) -Destination $root }
    } else {
        $compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
        $original = (Resolve-Path $Provider).Path
        & $compiler /nologo /target:exe /platform:anycpu /reference:System.Transactions.dll "/reference:$original" "/out:$root\Client.exe" "$PSScriptRoot\Client.cs" "$PSScriptRoot/../ReplicationTests.cs"
        if ($LASTEXITCODE) { throw "Framework compilation failed." }
        & $compiler /nologo /target:exe /platform:anycpu "/out:$root/ReferenceProbe.exe" "$PSScriptRoot\ReferenceProbe.cs"
        if ($LASTEXITCODE) { throw "Reference probe compilation failed." }
        & "$root/ReferenceProbe.exe" $original
        if ($LASTEXITCODE) { throw "CE 4 reference generation failed." }
    }
    Copy-Item "$PSScriptRoot/../../src/bin/Release/net8.0/System.Data.SqlServerCe.dll" $root
    & dotnet build "$PSScriptRoot/PluginHost.csproj" -c Release -warnaserror
    if ($LASTEXITCODE) { throw "Plugin host compilation failed." }
    foreach ($major in 8, 10) {
        $config = "$root/net$major.runtimeconfig.json"
        @{ runtimeOptions = @{ tfm = "net$major.0"; framework = @{ name = 'Microsoft.NETCore.App'; version = "$major.0.0" } } } |
            ConvertTo-Json -Depth 4 | Set-Content -Encoding ascii $config
        & dotnet exec --runtimeconfig $config "$root/ReferenceProbe.exe"
        if ($LASTEXITCODE) { throw "Reference resolution failed on .NET $major." }
        Copy-Item "$PSScriptRoot/../Fixtures/Legacy.sdf" "$root/Legacy$major.sdf"
        & dotnet exec --runtimeconfig $config "$root/Client.exe" "$root/Legacy$major.sdf" "$root/Created$major.sdf" $major
        if ($LASTEXITCODE) { throw "Precompiled client failed on .NET $major." }
        & dotnet exec --runtimeconfig $config "$PSScriptRoot/bin/Release/net8.0/PluginHost.dll" $root "$PSScriptRoot/../Fixtures/Legacy.sdf"
        if ($LASTEXITCODE) { throw "Plugin loading failed on .NET $major." }
    }
    if ($ExportClients) {
        New-Item -ItemType Directory -Path $ExportClients | Out-Null
        foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $root $file) -Destination $ExportClients }
    }
}
finally {
    if ((Split-Path $root -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Split-Path $root -Leaf) -match '^ce-framework-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
