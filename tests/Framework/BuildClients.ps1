param(
    [Parameter(Mandatory)][string]$Provider,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$root = (Resolve-Path -LiteralPath $OutputDirectory).Path
$compiler = "$env:WINDIR/Microsoft.NET/Framework/v4.0.30319/csc.exe"
$original = (Resolve-Path $Provider).Path
& $compiler /nologo /target:exe /platform:anycpu /reference:System.Transactions.dll "/reference:$original" "/out:$root\Client.exe" "$PSScriptRoot\Client.cs" "$PSScriptRoot/../ReplicationTests.cs"
if ($LASTEXITCODE) { throw "Framework compilation failed." }
& $compiler /nologo /target:exe /platform:anycpu "/out:$root/ReferenceProbe.exe" "$PSScriptRoot\ReferenceProbe.cs"
if ($LASTEXITCODE) { throw "Reference probe compilation failed." }
& "$root/ReferenceProbe.exe" $original
if ($LASTEXITCODE) { throw "CE 4 reference generation failed." }
