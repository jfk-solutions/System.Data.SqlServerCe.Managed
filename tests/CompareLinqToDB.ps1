#requires -Version 7.2
[CmdletBinding(DefaultParameterSetName='Run')]
param(
    [Parameter(Mandatory, ParameterSetName='Run')][string]$Provider,
    [Parameter(ParameterSetName='Run')][string]$DotNetHost = 'dotnet',
    [Parameter(ParameterSetName='Run')][ValidateSet('Full','Focused','Regression','BulkCopy','Joins','Queries')][string]$Suite = 'Full',
    [Parameter(Mandatory, ParameterSetName='Report')][string]$MicrosoftTrx,
    [Parameter(Mandatory, ParameterSetName='Report')][string]$ManagedTrx,
    [switch]$AllowActiveIssuePasses,
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) "ce-linq-$([guid]::NewGuid().ToString('N'))")
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
Write-Host "Comparison files in $root"

function Invoke-ProviderRun([string]$Name, [string]$Library) {
    $bin = "$checkout/.build/bin/$Name"
    Copy-Item "$checkout/.build/bin/Tests/Release/net10.0" $bin -Recurse
    Push-Location $bin
    try {
        $env:SQLCE_TEST_PROVIDER = $Library
        New-Item -ItemType Directory Database -Force | Out-Null
        Copy-Item "$checkout/Data/TestData.sdf" Database/TestData.sdf -Force
        Write-Host "Running $Name with $Library"
        & $DotNetHost linq2db.Tests.dll --provider SqlCe --settings "$checkout/.runsettings" --filter $filter `
            --report-trx --report-trx-filename "$Name.trx" --results-directory $root *> "$root/$Name.log"
        $status = $LASTEXITCODE
        Select-String -Path "$root/$Name.log" -Pattern '^\s*(total|failed|skipped|succeeded|duration):|discovered \d+ of' |
            ForEach-Object { Write-Host $_.Line }
        if ($status -notin 0,2) { throw "$Name test host exited with $status. See $root/$Name.log" }
        if ((Get-Content ce-provider.txt -Raw) -ne $Library) { throw "Unexpected $Name assembly" }
        $discovery = Select-String -Path "$root/$Name.log" -Pattern 'discovered (\d+) of' | Select-Object -First 1
        if (!$discovery) { throw "Missing $Name discovery count" }
        $expected[$Name] = [int]$discovery.Matches[0].Groups[1].Value
        if ($expected[$Name] -ne $count) { Write-Warning "Expected $count cases in $Suite, found $($expected[$Name])" }
    }
    finally { Pop-Location }
}

$expected = @{}
$issues = [Collections.Generic.List[string]]::new()
if ($PSCmdlet.ParameterSetName -eq 'Run') {
    $count = @{ Full = 11053; Focused = 84; Regression = 335; BulkCopy = 138; Joins = 658; Queries = 1208 }[$Suite]
    $revision = 'bb2b8a4635e74223a6b091d5fd283696617eb15a'
    $fixtures = @('a_CreateData', 'SqlCeTests')
    if ($Suite -eq 'BulkCopy') { $fixtures = @('a_CreateData', 'Tests.xUpdate.BulkCopyTests') }
    if ($Suite -in 'Joins','Queries') {
        $fixtures = @('a_CreateData', 'Tests.Linq.JoinTests', 'Tests.Linq.ConcatUnionTests', 'Tests.Linq.RightJoinMethodTests')
    }
    if ($Suite -eq 'Queries') {
        $fixtures += @('Tests.Linq.SelectQueryTests', 'Tests.Linq.WhereTests', 'Tests.Linq.PredicateTests', 'Tests.xUpdate.UpdateFromTests')
    }
    if ($Suite -eq 'Regression') {
        $fixtures += @(
            'DistinctTests.Distinct5', 'DataExtensionsTests.TestObject', 'EnumerableSourceTests',
            'ParameterTests.TestIQueryableParameterEvaluation', 'MathFunctionTests.Round12',
            'AggregationTests.NonNullable', 'Tests.Linq.ConditionalTests', 'Tests.Linq.BooleanTests',
            'Tests.Linq.OperatorsTests', 'Tests.Linq.DataTypesTests'
        )
    }
    $filter = if ($Suite -eq 'Full') { 'TestCategory != SkipCI' }
              else { ($fixtures | ForEach-Object { "FullyQualifiedName~$_" }) -join '|' }
    $native = (Resolve-Path $Provider).Path
    $DotNetHost = (Get-Command $DotNetHost -CommandType Application | Select-Object -First 1).Source
    $checkout = "$root/linq2db"
    dotnet build "$PSScriptRoot/../src" -c Release
    if ($LASTEXITCODE) { throw 'Provider build failed' }
    $managed = (Resolve-Path "$PSScriptRoot/../src/bin/Release/net8.0/System.Data.SqlServerCe.dll").Path
    if ((Get-FileHash $native).Hash -eq (Get-FileHash $managed).Hash) { throw 'Identical providers' }
    git init -q $checkout
    if ($LASTEXITCODE) { throw 'Cannot create upstream checkout' }
    $previous = $env:SQLCE_TEST_PROVIDER
    Push-Location $checkout
    try {
        git fetch -q --depth=1 https://github.com/linq2db/linq2db.git $revision
        if ($LASTEXITCODE) { throw 'Upstream fetch failed' }
        git checkout -q --detach $revision
        if ($LASTEXITCODE) { throw 'Upstream checkout failed' }
        '{"NET100":{"BasedOn":"LocalConnectionStrings","Providers":["SqlCe"],"DefaultConfiguration":"SqlCe"}}' |
            Set-Content UserDataProviders.json
        # The upstream loader hardcodes the installed DLL and swallows exceptions.
        $file = Resolve-Path Tests/Linq/TestsInitialization.cs
        $code = [IO.File]::ReadAllText($file)
        $code = $code.Replace('var path = IntPtr.Size == 4 ? pathx86 : pathx64;',
            'var path = Environment.GetEnvironmentVariable("SQLCE_TEST_PROVIDER") ?? (IntPtr.Size == 4 ? pathx86 : pathx64);')
        $code = $code.Replace('var assembly = Assembly.LoadFrom(path);',
            'var assembly = Assembly.LoadFrom(path); System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "ce-provider.txt"), assembly.Location);')
        [IO.File]::WriteAllText($file, $code)
        dotnet build Tests/Linq/Tests.csproj -f net10.0 -c Release -p:RunAnalyzers=false -m:4
        if ($LASTEXITCODE) { throw 'Upstream build failed' }
        Invoke-ProviderRun Microsoft $native
        Invoke-ProviderRun Managed $managed
    }
    finally {
        $env:SQLCE_TEST_PROVIDER = $previous
        Pop-Location
    }
    $MicrosoftTrx = "$root/Microsoft.trx"
    $ManagedTrx = "$root/Managed.trx"
}

$unexpectedPasses = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
function Read-Outcomes([string]$Name, [string]$Path) {
    # Skip large SQL traces and stack dumps. TRX definitions follow the results.
    $methods = @{}
    $results = [Collections.Generic.List[object]]::new()
    $xml = [Xml.XmlReader]::Create((Resolve-Path $Path).Path)
    try {
        while ($xml.Read()) {
            if ($xml.NodeType -ne 'Element') { continue }
            switch ($xml.LocalName) {
                UnitTestResult {
                    $row = @($xml.GetAttribute('testId'), $xml.GetAttribute('testName'), $xml.GetAttribute('outcome'), $false)
                    if ($Name -eq 'Managed' -and $row[2] -ceq 'Failed') {
                        # Only use the NUnit error message. Logs can quote other test failures.
                        $result = $xml.ReadSubtree()
                        try {
                            while ($result.Read()) {
                                if ($result.NodeType -ne 'Element') { continue }
                                if ($result.Depth -eq 1) { $output = $result.LocalName -eq 'Output' }
                                if ($result.Depth -eq 2) { $errorInfo = $result.LocalName -eq 'ErrorInfo' }
                                if ($output -and $errorInfo -and $result.Depth -eq 3 -and $result.LocalName -eq 'Message') {
                                    $row[3] = $result.ReadElementContentAsString().StartsWith(
                                        '[ActiveIssue] Test passed but is marked with [ActiveIssue] (', [StringComparison]::Ordinal)
                                    break
                                }
                            }
                        }
                        finally { $result.Dispose() }
                    }
                    $results.Add($row)
                }
                UnitTest { $id = $xml.GetAttribute('id') }
                TestMethod { $methods[$id] = $xml.GetAttribute('className') + '.' + $xml.GetAttribute('name') }
                RunInfo {
                    # MTP also emits an Error for exit 2 (completed with failed tests).
                    if ($xml.GetAttribute('outcome') -eq 'Error' -and
                        $xml.ReadInnerXml() -notmatch "Exit code indicates failure: '2'\.") {
                        throw "$Name test host error"
                    }
                }
                ResultSummary { $summary = $xml.GetAttribute('outcome') }
                Counters { $total = [int]$xml.GetAttribute('total') }
            }
        }
    }
    finally { $xml.Dispose() }
    Write-Host "$Name summary=$summary total=$total results=$($results.Count) discovered=$($expected[$Name])"
    if (!$total -or $total -ne $results.Count -or $summary -notin 'Completed','Failed') {
        $issues.Add("Incomplete $Name run")
    }
    $outcomes = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $setup = $false
    foreach ($row in $results) {
        $method = $methods[$row[0]]
        if (!$method -or !$row[1] -or !$row[2]) { throw "Missing $Name test identity or outcome" }
        if ($method -eq 'a_CreateData.CreateDatabase' -and $row[2] -eq 'Passed') { $setup = $true }
        $key = "$method $($row[1])"
        if (!$outcomes.ContainsKey($key)) { $outcomes[$key] = [Collections.Generic.List[string]]::new() }
        $outcomes[$key].Add($row[2])
        if ($row[3]) { [void]$unexpectedPasses.Add($key) }
    }
    if (!$setup) { $issues.Add("$Name database setup missing or failed") }
    if ($expected.ContainsKey($Name)) {
        # The full NUnit run reports the pinned mapper benchmark as skipped
        # in TRX even though non-explicit discovery excludes it. Keep it in
        # the comparison, and require every discovered case in addition.
        $discovered = $total
        $benchmark = 'Tests.Tools.Mapper.MapperTests.PerfTest PerfTest'
        if ($Suite -eq 'Full' -and $outcomes.ContainsKey($benchmark)) {
            if ($outcomes[$benchmark].Count -ne 1 -or $outcomes[$benchmark][0] -cne 'NotExecuted') {
                $issues.Add("Unexpected $Name explicit mapper benchmark result")
            }
            $discovered--
        }
        if ($expected[$Name] -ne $discovered) { $issues.Add("Incomplete $Name run") }
    }
    Write-Host "$Name reported $total cases"
    return $outcomes
}

$a = Read-Outcomes Microsoft $MicrosoftTrx
$b = Read-Outcomes Managed $ManagedTrx
$keys = [Collections.Generic.SortedSet[string]]::new($a.Keys, [StringComparer]::Ordinal)
$keys.UnionWith($b.Keys)
$report = foreach ($key in $keys) {
    $left = if ($a.ContainsKey($key)) { ($a[$key] | Sort-Object) -join ',' } else { 'Missing' }
    $right = if ($b.ContainsKey($key)) { ($b[$key] | Sort-Object) -join ',' } else { 'Missing' }
    $extra = $left -ceq 'NotExecuted' -and $right -ceq 'Failed' -and $unexpectedPasses.Contains($key)
    [pscustomobject]@{ Test = $key; Microsoft = $left; Managed = $right; Match = $left -ceq $right; ActiveIssuePass = $extra }
}
$report | Export-Csv "$root/comparison.csv" -NoTypeInformation
$report | Group-Object Microsoft, Managed | Select-Object Count, Name | Format-Table
$differences = @($report | Where-Object { !$_.Match })
if ($issues.Count) { throw ($issues -join ', ') }
if ($differences.Count) {
    $differences | Select-Object -First 12 | Format-Table -Wrap
    if (!$AllowActiveIssuePasses -or @($differences | Where-Object { !$_.ActiveIssuePass }).Count) {
        throw "$($differences.Count) differing test groups. See $root/comparison.csv"
    }
    Write-Warning "$($differences.Count) Microsoft skips passed under managed SQL and were flagged by upstream ActiveIssue."
}
if ($PSCmdlet.ParameterSetName -eq 'Run' -and ($expected.Microsoft -ne $count -or $expected.Managed -ne $count)) {
    throw "Unexpected number of tests in $Suite. Review the discovery logs and comparison.csv."
}
# A completed host may return 2 for failures shared by both providers.
# Report the comparison result after all completeness and parity checks.
exit 0
