param([Parameter(Mandatory=$true)][string]$Provider)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Provider).Path)
$flags = [Reflection.BindingFlags]'Public,DeclaredOnly,Instance,Static'
$lines = foreach ($type in $assembly.GetExportedTypes()) {
    $name = $type.FullName
    "type $name : $($type.BaseType.FullName)"
    foreach ($method in $type.GetMethods($flags) + $type.GetConstructors($flags)) {
        "$name $method"
    }
    foreach ($field in $type.GetFields($flags)) {
        if ($field.IsLiteral) { "$name $field = $($field.GetRawConstantValue())" }
        else { "$name $field" }
    }
}
[Array]::Sort($lines, [StringComparer]::Ordinal)
[IO.File]::WriteAllLines("$PSScriptRoot/SqlCe4.contract", [string[]]$lines)
Add-Type -Path "$PSScriptRoot/ApiMetadata.cs" -ReferencedAssemblies @(
    'System.Data.dll', 'System.Xml.dll', 'System.Core.dll', (Resolve-Path $Provider).Path)
[ApiMetadata]::Export("$PSScriptRoot/SqlCe4.metadata")
