#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Provider,
    [ValidateRange(5000,1000000)][int[]]$Sizes = @(5000,50000,100000,1000000)
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ("ce-providers-" + [guid]::NewGuid())
$native = Join-Path $root 'native'
$project = Join-Path $PSScriptRoot 'Providers'
$original = (Resolve-Path $Provider).Path
$compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
try {
    New-Item -ItemType Directory -Path $native | Out-Null
    Copy-Item (Join-Path (Split-Path $original) '*') $native -Recurse
    & $compiler /nologo /define:NATIVE /optimize+ /platform:x86 "/out:$native/Providers.exe" "/reference:$original" "$project\Program.cs" | Out-Host
    if ($LASTEXITCODE) { throw 'CE 4 benchmark compilation failed.' }
    dotnet build $project -c Release -r win-x86 | Out-Host
    if ($LASTEXITCODE) { throw 'Modern benchmark compilation failed.' }

    $results = foreach ($name in 'CE4','Microsoft.Data.Sqlite','System.Data.SQLite','Managed') {
        $exe = if ($name -eq 'CE4') { "$native/Providers.exe" } else { "$project/bin/Release/net10.0/win-x86/Providers.exe" }
        foreach ($size in $Sizes) {
            Write-Host "Running $name with $size rows"
            $samples = & $exe $name $size $root
            if ($LASTEXITCODE -or $samples.Count -ne 27) { throw "Incomplete run for $name with $size rows." }
            $samples
        }
    }
    'Provider,Rows,Run,Workload,Milliseconds'
    $results
}
finally {
    if ((Split-Path $root -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Split-Path $root -Leaf) -match '^ce-providers-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
