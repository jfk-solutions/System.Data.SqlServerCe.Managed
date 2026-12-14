#Requires -Version 7.0
param([string]$AdditionalHost, [string]$PackagePath, [string]$ExpectedVersion)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/..")
$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$work = Join-Path $temp ("ce-package-" + [guid]::NewGuid())
$feed = Join-Path $work "feed"
$client = Join-Path $work "client"
$id = "System.Data.SqlServerCe.Managed"
$assembly = "System.Data.SqlServerCe.dll"

function Invoke-DotnetChecked {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)." }
}

New-Item -ItemType Directory -Path $work | Out-Null
try {
    New-Item -ItemType Directory -Path $feed, $client | Out-Null
    if ($PackagePath) {
        Copy-Item -LiteralPath $PackagePath -Destination $feed
    }
    else {
        Invoke-DotnetChecked pack "$root/src/System.Data.SqlServerCe.csproj" -c Release -o $feed -warnaserror
    }
    $package = @(Get-ChildItem -LiteralPath $feed -Filter '*.nupkg')
    if ($package.Count -ne 1) { throw "Expected a single package." }
    $zip = [IO.Compression.ZipFile]::OpenRead($package[0].FullName)
    try {
        $names = $zip.Entries.FullName
        $payload = @($names | Where-Object { $_ -notmatch '^(_rels/|package/services/metadata/|\[Content_Types\]\.xml$)' })
        if (Compare-Object @("$id.nuspec", "README.md", "lib/net8.0/$assembly") $payload -CaseSensitive) {
            throw "Unexpected package payload: $payload"
        }
        $reader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
        try { $spec = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        if ($spec.package.metadata.id -cne $id -or $spec.GetElementsByTagName('dependency').Count) {
            throw "Unexpected package identity or dependencies."
        }
        $version = $spec.package.metadata.version
        if ($ExpectedVersion -and $version -cne $ExpectedVersion) {
            throw "Expected package version $ExpectedVersion, found $version."
        }
        $license = $spec.package.metadata.license
        if ($license.type -cne 'expression' -or $license.InnerText -cne 'MIT') {
            throw "Expected an MIT license expression."
        }
        $stream = $zip.GetEntry("lib/net8.0/$assembly").Open()
        $memory = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($memory)
            $memory.Position = 0
            $hash = (Get-FileHash -InputStream $memory).Hash
            $memory.Position = 0
            $pe = [System.Reflection.PortableExecutable.PEReader]::new($memory)
            try {
                $flags = $pe.PEHeaders.CorHeader.Flags
                $meta = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
                if ($meta.GetAssemblyDefinition().Version -ne [version]'4.0.0.0') {
                    throw "The assembly version must remain 4.0.0.0."
                }
                $imports = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableRowCount(
                    $meta, [System.Reflection.Metadata.Ecma335.TableIndex]::ImplMap)
                if (!$flags.HasFlag([System.Reflection.PortableExecutable.CorFlags]::ILOnly) -or
                    $flags.HasFlag([System.Reflection.PortableExecutable.CorFlags]::Requires32Bit) -or $imports) {
                    throw "Expected portable managed IL without native method imports."
                }
            }
            finally { $pe.Dispose() }
        }
        finally { $stream.Dispose(); $memory.Dispose() }
    }
    finally { $zip.Dispose() }

    Copy-Item -LiteralPath "$root/samples/PackageClient/PackageClient.csproj", "$root/samples/PackageClient/Program.cs" -Destination $client
    $project = Join-Path $client 'PackageClient.csproj'
    if ($PackagePath) {
        # Only the temporary client should follow the release tag.
        [xml]$sample = Get-Content -Raw -LiteralPath $project
        $sample.Project.ItemGroup.PackageReference.Version = "[$version]"
        $sample.Save($project)
    }
    Invoke-DotnetChecked restore $project --source $feed --packages "$work/packages"
    foreach ($tfm in 'net8.0', 'net10.0') {
        Invoke-DotnetChecked run --project $project --no-restore -c Release -f $tfm
        if ((Get-FileHash -LiteralPath "$client/bin/Release/$tfm/$assembly").Hash -ne $hash) {
            throw "The $tfm client did not receive the packaged DLL."
        }
        if ($AdditionalHost) {
            & $AdditionalHost "$client/bin/Release/$tfm/PackageClient.dll"
            if ($LASTEXITCODE) { throw "Additional host failed to run the $tfm client." }
        }
    }
}
finally {
    if ([IO.Path]::GetDirectoryName($work) -eq $temp -and
        [IO.Path]::GetFileName($work) -match '^ce-package-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
