# Read-only file checks. Never opens SQL, sends email, or touches Drive.
param([Parameter(Mandatory=$true)][string]$SiteRoot, [switch]$IsolationSmoke)
$ErrorActionPreference = 'Stop'
# File-only validation: reject filesystem aliases/junctions/links before reading any
# configuration, and suppress XML parser messages that may contain credential text.
function Assert-NoReparsePoint([System.IO.FileSystemInfo]$Item) {
    for ($current = $Item; $null -ne $current;) {
        if (($current.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Reparse points are not allowed in QA configuration paths.'
        }
        if ($current -is [System.IO.FileInfo]) { $current = $current.Directory }
        else { $current = $current.Parent }
    }
}
try { $rootItem = Get-Item -LiteralPath $SiteRoot -Force -ErrorAction Stop }
catch { throw 'QA configuration root is unavailable.' }
if ($rootItem.PSProvider.Name -ne 'FileSystem' -or -not $rootItem.PSIsContainer -or
    $rootItem.Name -cne 'QA_itexam' -or $rootItem.FullName.StartsWith('\\')) {
    throw 'Expected the dedicated local QA_itexam root only.'
}
Assert-NoReparsePoint $rootItem
$root = $rootItem.FullName.TrimEnd([System.IO.Path]::DirectorySeparatorChar)
function Get-QaPlainConfig([string]$Relative) {
    # Only fixed, caller-independent filenames below are read by this script.
    try { $item = Get-Item -LiteralPath (Join-Path $root $Relative) -Force -ErrorAction Stop }
    catch { throw 'Required QA configuration file is unavailable.' }
    $prefix = $root + [System.IO.Path]::DirectorySeparatorChar
    if ($item.PSProvider.Name -ne 'FileSystem' -or $item.PSIsContainer -or
        -not $item.FullName.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Unsafe QA configuration path.'
    }
    Assert-NoReparsePoint $item
    if ($item.Length -gt 1048576) { throw 'QA configuration file is oversized.' }
    return $item
}
function Read-QaXml([string]$Relative) {
    $reader = $null
    try {
        $item = Get-QaPlainConfig $Relative
        $settings = [System.Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $settings.MaxCharactersInDocument = 1048576
        $doc = [System.Xml.XmlDocument]::new()
        $doc.XmlResolver = $null
        $reader = [System.Xml.XmlReader]::Create($item.FullName, $settings)
        $doc.Load($reader)
        return ,$doc
    } catch {
        throw 'Invalid or unsafe QA XML configuration (content suppressed).'
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
    }
}
$web = Read-QaXml 'Web.config'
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
$connections = Read-QaXml 'App_Data\ITExamConfig\connectionStrings.config'
$entries = @($connections.connectionStrings.add)
if ($entries.Count -ne 1 -or $entries[0].name -cne 'ItExamDbConnection' -or $entries[0].providerName -ne 'System.Data.SqlClient') { throw 'Expected exactly one named QA connection.' }
try { $builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$entries[0].connectionString) } catch { throw 'Invalid SQL configuration syntax (value suppressed).' }
if ($builder.InitialCatalog -cne 'nhtuymh5_test_ai' -or [string]::IsNullOrWhiteSpace($builder.DataSource) -or $builder.AttachDBFilename -or $builder.FailoverPartner -or -not $builder.MultipleActiveResultSets -or $builder.PersistSecurityInfo) { throw 'Connection rejected: expected exact QA catalog, MARS=true and no attachment or failover.' }
$mk = Read-QaXml 'App_Data\ITExamConfig\machineKey.config'
if ($mk.machineKey.validationKey -notmatch '^[0-9A-Fa-f]{128}$' -or $mk.machineKey.decryptionKey -notmatch '^[0-9A-Fa-f]{64}$' -or
    $mk.machineKey.validation -ne 'HMACSHA256' -or $mk.machineKey.decryption -ne 'AES') { throw 'Expected dedicated generated QA machine key.' }
$app = Read-QaXml 'AppSettings.config'
$settings = @{}
foreach ($item in $app.appSettings.add) { if ($settings.ContainsKey($item.key)) { throw 'Duplicate QA app setting.' }; $settings[$item.key] = [string]$item.value }
$expected = @{'GoogleDrive:ServiceAccountKeyPath'='~/App_Data/QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json';'GoogleEmail:ServiceAccountKeyPath'='~/App_Data/QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json'}
if ($IsolationSmoke) { $expected['QA:IsolationMode'] = 'true' }
if ($settings.Count -ne $expected.Count) { throw 'Unexpected QA app settings; choose the correct full QA or isolation smoke mode.' }
foreach ($key in $expected.Keys) { if ($settings[$key] -cne $expected[$key]) { throw 'QA external-service settings rejected.' } }
foreach ($key in @('QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json','QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json','keys_sa.json','SA.json')) { if (Test-Path -LiteralPath (Join-Path $root "App_Data\$key")) { throw 'Unexpected Google key file in QA root.' } }
foreach ($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH')) { if ([Environment]::GetEnvironmentVariable($key)) { throw 'Inherited email key environment variable detected.' } }
$null = Read-QaXml 'Views\Web.config'
if ($IsolationSmoke) {
    Write-Host 'File checks PASS: exact QA SQL catalog, isolation smoke enabled, Session Off, explicit unavailable Google keys. No SQL connection performed. Verify effective IIS request gating, network isolation and protected file ACL separately.'
} else {
    Write-Host 'File checks PASS: exact QA SQL catalog, SQL session same connection, explicit unavailable Google keys. No SQL connection performed. Verify effective IIS environment, SQL login scope, network isolation, schema and empty Drive jobs separately.'
}
