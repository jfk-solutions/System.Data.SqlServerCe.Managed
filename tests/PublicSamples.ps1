# Run under PowerShell 7. The optional Microsoft scan uses Windows PowerShell x86.
param([string]$Provider, [string]$NativeCopy, [string]$Changed, [switch]$RoundTrip)
$ErrorActionPreference = 'Stop'
if ($NativeCopy) {
    [Reflection.Assembly]::LoadFrom($Provider) | Out-Null
    Add-Type -Path "$PSScriptRoot/PublicSample.cs" -ReferencedAssemblies @($Provider, 'System.Data.dll', 'System.Xml.dll')
    if ($Changed) { [PublicSample]::Restore($NativeCopy, $Changed) }
    else { [PublicSample]::Scan($NativeCopy) }
    return
}

if ($RoundTrip -and !$Provider) { throw 'RoundTrip requires the Microsoft CE 4 provider.' }
$toolbox = 'https://raw.githubusercontent.com/ErikEJ/SqlCeToolbox/b7317c7e7a00d04c11286db2e6c5a199e3fd9aa7/src/API/SqlCeScripting40/Tests'
$linq = 'https://raw.githubusercontent.com/linq2db/linq2db/7277b667f76e8a9767fb043337cbc509b0aa6493/Data'
$chinook = 'https://downloads.slashdb.com/chinook'
$music = '11 15607 F709E1498A218A7C12686DF2846B175DA1E2027212DF9F29633BAB443CAE28A4'
# Each CE 4.0.8876.1 reference contains the table count, row count and typed data digest.
$bl = 'https://raw.githubusercontent.com/igor-tkachev/bltoolkit'
$mini = 'https://raw.githubusercontent.com/ClusterReply/minisqlquery-old/127cab76c1e81c53c05a3cdf495ee793d8515a31/trunk/TestDatabases'
$samples = @(
    @{ Url='https://raw.githubusercontent.com/kazinoup/WebMatrixTutorial_Movies/4fcabad5daf581c85733dafc31bd42023a073bbb/App_Data/movies.sdf'; Hash='396C12277C9D6133E7B8FB0B62153E16F58FC2284756FF674BD9E06898CED9EC'
       Reference='1 6 C48EB3F6305FA776494A6CA1E879F270F96CF6CFFA2CCEA9DBF8BC6C758719DE' }
    @{ Url='https://raw.githubusercontent.com/zzhong1/MovieList/3cd0d825212c54ac83eff1ea040dbfa6780e9f4b/App_Data/Movie%20List.sdf'; Hash='8DB39112D9CF3A5AF0BDB99E196640A497FFAD4F0BA3B11A4FD2EBBCEC097AD6'
       Reference='1 5 1D180F753E14950B02F0305E182CFDA4D85539E5B8A4F005EA49A5D2EB560D37' }
    @{ Url='https://raw.githubusercontent.com/jamestjat/sqlce/c4362d519f8002d9b627f956f6b2fb60efedcbcc/data/Depropanizer.sdf'; Hash='D8AFB1FD522B2519D2DB36B2DD78FB6DD84AF6E2B7C968D85DEFD0173A5C4EB7'
       Reference='98 5422 EFA996EDFA61AD085CF9D1783D6698014115E973765F4986F831D45CFA86D3A9' }
    @{ Url="$mini/Northwind.sdf"; Hash='A01CDAEF7150B38E4710D02FEB23935AA709ABBBB8943A472135B20A6ABC6BC0'
       Reference='8 4121 9CDBE97A5E38F49EF672A733BDA8F0D08ADE9E45E17728C01F8D7D5381045567' }
    @{ Url="$mini/sqlce-test.sdf"; Hash='48B66C5A07D33436273FAEF4EB3D008560ECBBD799FFABC2F97C6276C031893F'
       Reference='2 4 980CC24A8A05EA54119939FD6A5B733B6921FEE1059945A949A0860A34DA373F' }
    @{ Url="$bl/089fbf3298ac57e46ae919f8ed17a1091db2412e/Data/BLToolkitData.sdf"; Hash='F044F4B29D38F0F10545B747D848A0138D309C9042EF9ADDE977E00EA327D67D'
       Reference='11 64 0A49E3E89A08FE4CA78F8899D1CB88130FDB3EFAAF725264B8768C768C99CC9D' }
    @{ Url="$bl/8f73ee4d89a4612acb0057696a6e6816e430529a/Data/BLToolkitData.sdf"; Hash='8C1E329C6AA7F0E01DDDFBD1167B0C58A7FF41CC364D5D857AD78987F9418849'
       Reference='10 61 62DA31A0136DD6D3E043FD565485EE0DCD41AFFDF74FA9375F20E1D8A7E62F0D' }
    @{ Url="$bl/f006d67db80a6de4958e2f2e46f44040a244b3f3/Data/BLToolkitData.sdf"; Hash='72822F2749641AF3348A020C4D4260E191BFA0847514F4C171386C99AD530389'
       Reference='10 61 66587A507DD7552B6464B9F77D50291949B3869C006AFCAA01C392DFB33E4C13' }
    @{ Url='https://raw.githubusercontent.com/linq2db/linq2db/bf5086f7ef9c8626cb92becd278c40162e41bf42/Data/TestData.sdf'; Hash='0DBEC201742B9B12B1E78C6D399F2B216BAEC455DEBA3CB58FBCABEDAEC221C6'
       Reference='10 64 631D8406B13B45AEC9942B3DB60A3B793A3BC56484E26FC4B78F01A008EF5726' }
    @{ Url='https://raw.githubusercontent.com/ErikEJ/SqlCeToolbox/b7317c7e7a00d04c11286db2e6c5a199e3fd9aa7/src/GUI/SqlCe35Toolbox/Resources/SqlCe35AddinStore.sdf'; Hash='473FAFC7A414591A5A453F5B2AC7F2AD1E7E12691A0755CDFE42E4D8640BF5A7'
       Reference='0 0 E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855' }
    @{ Url="$toolbox/Northwind.sdf"; Hash='925280DC8D342E64DA3B9154785D5230700EA74B36D6A4C601C231DFC5029C33'
       Reference='13 3308 C463811AACC67B6CDDD7467D14542845336D9C8592C895B34736544756EA6D75' }
    @{ Url="$toolbox/composite_foreign_key.sdf"; Hash='236C7491EE66CF3436B784DB05B6E1BF102D9213F9B1FC45B16530897942E791'
       Reference='2 1 BA774B74A33B2C3EB6DFDBAD2E598397BF0C6B388D1BA7BB72DDEA96C8759D7A' }
    @{ Url="$linq/TestData.sdf"; Hash='7F1461A8BA25884078AD5E53921320E1BA810486472D6CB2882CC2758C7E4811'
       Reference='16 92 89DCA1011E5B5C826222356931BA0E5D4EC241D696A1F825222ED9924C027A50' }
    @{ Url="$chinook/Chinook_SqlServerCompact.sdf"; Hash='B5FCF718E01A29A4262C5BF9F6B402D4805A3EE0828D0291FAF3C958EA02A417'
       Reference=$music }
    @{ Url="$chinook/Chinook_SqlServerCompact_AutoIncrementPKs.sdf"; Hash='FE555E69FE5720DFDBE3FB1E9A1A8EBAE0BACB4C0B809F2DE0FA0F9D8D6FA077'
       Reference=$music }
)
dotnet build "$PSScriptRoot/InteropTests.csproj" -c Release
if ($LASTEXITCODE) { throw 'Managed client compilation failed.' }
foreach ($sample in $samples) {
    $file = [IO.Path]::Combine([IO.Path]::GetTempPath(), [guid]::NewGuid().ToString() + '.sdf')
    $name = $sample.Url.Split('/')[-1]
    try {
        Invoke-WebRequest $sample.Url -OutFile $file
        if ((Get-FileHash $file).Hash -cne $sample.Hash) { throw "Unexpected download for $name" }
        $actual = dotnet "$PSScriptRoot/bin/Release/net8.0/InteropTests.dll" --sample $file
        if ($LASTEXITCODE -or $actual -cne $sample.Reference) { throw "Unexpected managed scan of $name ($actual)" }
        if ((Get-FileHash $file).Hash -cne $sample.Hash) { throw "Managed scan changed $name" }
        if ($Provider) {
            $host86 = "$env:WINDIR/SysWOW64/WindowsPowerShell/v1.0/powershell.exe"
            $reference = & $host86 -NoProfile -File $PSCommandPath -Provider (Resolve-Path $Provider).Path -NativeCopy $file
            if ($LASTEXITCODE -or $reference -cne $sample.Reference) { throw "Unexpected native scan of $name ($reference)" }
        }
        if ($RoundTrip) {
            $copy = "$file.write.sdf"
            try {
                $changed = dotnet "$PSScriptRoot/bin/Release/net8.0/InteropTests.dll" --sample-write $file $copy
                if ($LASTEXITCODE -or $changed -eq $actual) { throw "Managed write failed for $name" }
                $restored = & $host86 -NoProfile -File $PSCommandPath -Provider (Resolve-Path $Provider).Path -NativeCopy $copy -Changed $changed
                if ($LASTEXITCODE -or $restored -cne $actual) { throw "Native restore failed for $name" }
                $final = dotnet "$PSScriptRoot/bin/Release/net8.0/InteropTests.dll" --sample $copy
                if ($LASTEXITCODE -or $final -cne $actual) { throw "Managed reopen failed for $name" }
            }
            finally { if (Test-Path -LiteralPath $copy) { Remove-Item -LiteralPath $copy } }
        }
        Write-Host "$name $actual"
    }
    finally { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
}
