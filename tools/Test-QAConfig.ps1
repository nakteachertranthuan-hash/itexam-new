# Read-only file checks. Never opens SQL, sends email, or touches Drive.
param([Parameter(Mandatory=$true)][string]$SiteRoot, [switch]$IsolationSmoke)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $SiteRoot).Path
if ((Split-Path $root -Leaf) -cne 'QA_itexam') { throw 'Expected the dedicated QA_itexam root only.' }
[xml]$web = Get-Content -LiteralPath (Join-Path $root 'Web.config') -Raw
if ($web.configuration.connectionStrings.configSource -cne 'App_Data\ITExamConfig\connectionStrings.config' -or
    $web.configuration.appSettings.configSource -cne 'AppSettings.config' -or
    $web.configuration.'system.web'.machineKey.configSource -cne 'App_Data\ITExamConfig\machineKey.config') { throw 'Unsafe configSource layout.' }
if ($web.configuration.'system.web'.compilation.debug -ne 'false' -or $web.configuration.'system.web'.customErrors.mode -notin @('RemoteOnly','On')) { throw 'Disable debugging/public detailed errors before activation.' }
$session = $web.configuration.'system.web'.sessionState
$modules = $web.configuration.'system.webServer'.modules
if ($IsolationSmoke) {
    if ($session.mode -cne 'Off' -or $session.HasAttribute('customProvider') -or $session.SelectSingleNode('providers') -or
        $modules.runAllManagedModulesForAllRequests -cne 'true' -or $modules.SelectSingleNode("add[@name='Session']") -or
        -not $modules.SelectSingleNode("remove[@name='Session']")) { throw 'Isolation smoke requires Session Off, no async provider, all managed requests gated.' }
} else {
    $provider = @($session.providers.add | Where-Object { $_.name -eq 'SqlSessionStateProviderAsync' })
    if ($session.mode -ne 'Custom' -or $provider.Count -ne 1 -or $provider[0].connectionStringName -cne 'ItExamDbConnection') { throw 'Session storage does not use the QA connection.' }
}
[xml]$connections = Get-Content -LiteralPath (Join-Path $root 'App_Data\ITExamConfig\connectionStrings.config') -Raw
$entries = @($connections.connectionStrings.add)
if ($entries.Count -ne 1 -or $entries[0].name -cne 'ItExamDbConnection' -or $entries[0].providerName -ne 'System.Data.SqlClient') { throw 'Expected exactly one named QA connection.' }
try { $builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$entries[0].connectionString) } catch { throw 'Invalid SQL configuration syntax (value suppressed).' }
if ($builder.InitialCatalog -cne 'nhtuymh5_test_ai' -or [string]::IsNullOrWhiteSpace($builder.DataSource) -or $builder.AttachDBFilename -or $builder.FailoverPartner -or -not $builder.MultipleActiveResultSets -or $builder.PersistSecurityInfo) { throw 'Connection rejected: expected exact QA catalog, MARS=true and no attachment or failover.' }
[xml]$mk = Get-Content -LiteralPath (Join-Path $root 'App_Data\ITExamConfig\machineKey.config') -Raw
if ($mk.machineKey.validationKey -notmatch '^[0-9A-Fa-f]{128}$' -or $mk.machineKey.decryptionKey -notmatch '^[0-9A-Fa-f]{64}$' -or
    $mk.machineKey.validation -ne 'HMACSHA256' -or $mk.machineKey.decryption -ne 'AES') { throw 'Expected dedicated generated QA machine key.' }
[xml]$app = Get-Content -LiteralPath (Join-Path $root 'AppSettings.config') -Raw
$settings = @{}
foreach ($item in $app.appSettings.add) { if ($settings.ContainsKey($item.key)) { throw 'Duplicate QA app setting.' }; $settings[$item.key] = [string]$item.value }
$expected = @{'GoogleDrive:ServiceAccountKeyPath'='~/App_Data/QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json';'GoogleEmail:ServiceAccountKeyPath'='~/App_Data/QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json'}
if ($IsolationSmoke) { $expected['QA:IsolationMode'] = 'true' }
if ($settings.Count -ne $expected.Count) { throw 'Unexpected QA app settings; choose the correct full QA or isolation smoke mode.' }
foreach ($key in $expected.Keys) { if ($settings[$key] -cne $expected[$key]) { throw 'QA external-service settings rejected.' } }
foreach ($key in @('QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json','QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json','keys_sa.json','SA.json')) { if (Test-Path -LiteralPath (Join-Path $root "App_Data\$key")) { throw 'Unexpected Google key file in QA root.' } }
foreach ($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH')) { if ([Environment]::GetEnvironmentVariable($key)) { throw 'Inherited email key environment variable detected.' } }
if (-not (Test-Path -LiteralPath (Join-Path $root 'Views\Web.config'))) { throw 'Missing reviewed MVC Views configuration.' }
if ($IsolationSmoke) {
    Write-Host 'File checks PASS: exact QA SQL catalog, isolation smoke enabled, Session Off, explicit unavailable Google keys. No SQL connection performed. Verify effective IIS request gating, network isolation and protected file ACL separately.'
} else {
    Write-Host 'File checks PASS: exact QA SQL catalog, SQL session same connection, explicit unavailable Google keys. No SQL connection performed. Verify effective IIS environment, SQL login scope, network isolation, schema and empty Drive jobs separately.'
}
