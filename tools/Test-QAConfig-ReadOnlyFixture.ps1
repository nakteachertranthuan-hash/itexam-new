# Disposable, local malformed-file/alias fixtures only. No SQL, Drive, IIS or credentials.
$ErrorActionPreference = 'Stop'
$validator = Join-Path $PSScriptRoot 'Test-QAConfig.ps1'
$parent = Join-Path ([System.IO.Path]::GetTempPath()) ("qa-file-guard-" + [Guid]::NewGuid().ToString('N'))
$root = Join-Path $parent 'QA_itexam'
$aliasParent = Join-Path $parent 'alias'
$junction = Join-Path $aliasParent 'QA_itexam'
$web = Join-Path $root 'Web.config'
$sentinel = 'SYNTHETIC_CONTENT_MUST_NOT_BE_ECHOED'
function Assert-Rejected([string]$Expected, [string]$RootPath = $root) {
    $failed = $false
    try { & $validator -SiteRoot $RootPath | Out-Null }
    catch {
        $failed = $true
        $message = $_.Exception.Message
        if ($message -notlike "*$Expected*" -or $message.Contains($sentinel)) {
            throw 'QA read-only guard did not return the expected sanitized error.'
        }
    }
    if (-not $failed) { throw 'QA read-only guard accepted an invalid fixture.' }
}
try {
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    # A valid XML document reaches the existing configSource check; parser is not always failing.
    Set-Content -LiteralPath $web -Value '<configuration />' -Encoding UTF8
    Assert-Rejected 'Unsafe configSource layout'
    # Raw XML parse exceptions can include offending text. Never return that text.
    Set-Content -LiteralPath $web -Value ('<configuration><add value="' + $sentinel + '" value="' + $sentinel + '" /></configuration>') -Encoding UTF8
    Assert-Rejected 'Invalid or unsafe QA XML configuration (content suppressed)'
    # Internal DTD only; no URL/entity is dereferenced even in the negative test.
    Set-Content -LiteralPath $web -Value '<!DOCTYPE configuration [<!ELEMENT configuration ANY>]><configuration />' -Encoding UTF8
    Assert-Rejected 'Invalid or unsafe QA XML configuration (content suppressed)'
    Set-Content -LiteralPath $web -Value ('<configuration>' + ('x' * 1048576) + '</configuration>') -Encoding UTF8
    Assert-Rejected 'Invalid or unsafe QA XML configuration (content suppressed)'
    Remove-Item -LiteralPath $web -Force
    Assert-Rejected 'Invalid or unsafe QA XML configuration (content suppressed)'
    # A syntactically valid full-mode configuration reaches the existing exact catalog
    # guard without opening SQL, including the independently parsed configSource file.
    Set-Content -LiteralPath $web -Value @'
<configuration>
  <connectionStrings configSource="App_Data\ITExamConfig\connectionStrings.config" />
  <appSettings configSource="AppSettings.config" />
  <system.web>
    <machineKey configSource="App_Data\ITExamConfig\machineKey.config" />
    <compilation debug="false" />
    <customErrors mode="RemoteOnly" />
    <sessionState mode="Custom" customProvider="SqlSessionStateProviderAsync">
      <providers><add name="SqlSessionStateProviderAsync" connectionStringName="ItExamDbConnection" /></providers>
    </sessionState>
  </system.web>
</configuration>
'@ -Encoding UTF8
    $configDir = Join-Path $root 'App_Data\ITExamConfig'
    New-Item -ItemType Directory -Path $configDir -Force | Out-Null
    $connections = Join-Path $configDir 'connectionStrings.config'
    Set-Content -LiteralPath $connections -Value ('<connectionStrings><add name="ItExamDbConnection" connectionString="' + $sentinel + '" connectionString="' + $sentinel + '"/></connectionStrings>') -Encoding UTF8
    Assert-Rejected 'Invalid or unsafe QA XML configuration (content suppressed)'
    Set-Content -LiteralPath $connections -Value '<connectionStrings><add name="ItExamDbConnection" providerName="System.Data.SqlClient" connectionString="Data Source=(localdb)\ITExam_CI;Initial Catalog=ITExam_QA_RejectFixture;Integrated Security=True;MultipleActiveResultSets=True;Persist Security Info=False" /></connectionStrings>' -Encoding UTF8
    Assert-Rejected 'Connection rejected: expected exact QA catalog'
    # Windows junction to an owned disposable fixture, never another hosting directory.
    New-Item -ItemType Directory -Path $aliasParent -Force | Out-Null
    New-Item -ItemType Junction -Path $junction -Target $root -ErrorAction Stop | Out-Null
    Assert-Rejected 'Reparse points are not allowed' $junction
    Write-Host 'PASS: local QA read-only XML guard rejects malformed, DTD, oversized, missing and junction fixtures without echoing contents.'
} finally {
    # Remove the exact junction itself before recursively removing only our own temp fixture.
    if (Test-Path -LiteralPath $junction) {
        & cmd.exe /D /C ('rmdir "' + $junction + '"') | Out-Null
        if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath $junction)) {
            throw 'Unable to safely remove owned QA fixture junction; recursive cleanup withheld.'
        }
    }
    if (Test-Path -LiteralPath $parent) { Remove-Item -LiteralPath $parent -Recurse -Force -ErrorAction Stop }
}
