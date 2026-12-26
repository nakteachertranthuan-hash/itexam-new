# Read-only file checks. Never opens SQL, sends email, or touches Drive.
param([Parameter(Mandatory=$true)][string]$SiteRoot, [switch]$IsolationSmoke, [switch]$FunctionalQa)
$ErrorActionPreference = 'Stop'
if ($IsolationSmoke -and $FunctionalQa) { throw 'Choose only one isolation QA mode.' }
$root = (Resolve-Path -LiteralPath $SiteRoot).Path
if (-not $FunctionalQa) {
if ((Split-Path $root -Leaf) -cne 'QA_itexam') { throw 'Expected the dedicated QA_itexam root only.' }
}
$targetPath = Join-Path $root 'App_Data\ITExamConfig\qa-functional-target.xml'
if (-not $FunctionalQa -and (Test-Path -LiteralPath $targetPath)) { throw 'Functional target manifest must be absent outside functional mode.' }
$target = $null
if ($FunctionalQa) {
    try {
        if ((Get-Item -LiteralPath $targetPath).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse file.' }
        $current = (Get-Item -LiteralPath $targetPath).Directory
        while ($current) {
            if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse directory.' }
            $current = $current.Parent
        }
        $readerSettings = [System.Xml.XmlReaderSettings]::new()
        $readerSettings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
        $readerSettings.XmlResolver = $null
        $readerSettings.MaxCharactersInDocument = 8192
        $reader = [System.Xml.XmlReader]::Create($targetPath,$readerSettings)
        try { $targetDoc = [System.Xml.XmlDocument]::new(); $targetDoc.XmlResolver = $null; $targetDoc.Load($reader) }
        finally { $reader.Dispose() }
        $target = $targetDoc.DocumentElement
        $attrs = @('environment','host','physicalRoot','dataSource','catalog','login','databaseUser','originalLogin','serverName','runId','nonceSha256')
        if ($target.Name -cne 'qaFunctionalTarget' -or $target.Attributes.Count -ne $attrs.Count -or $target.ChildNodes.Count -ne 0) { throw 'Manifest structure.' }
        foreach ($attr in $attrs) { if (-not $target.HasAttribute($attr) -or [string]::IsNullOrWhiteSpace($target.GetAttribute($attr))) { throw 'Manifest attributes.' } }
        [Guid]$runId = [Guid]::Empty
        if ($target.environment -cne 'isolated-qa' -or [Uri]::CheckHostName($target.host) -ne [UriHostNameType]::Dns -or
            $target.host -cne $target.host.ToLowerInvariant() -or $target.host.EndsWith('.') -or
            $target.physicalRoot -ine $root -or $root.Contains('~') -or
            $target.catalog -in @('master','model','msdb','tempdb','distribution','resource') -or $target.login -cne $target.originalLogin -or
            $target.nonceSha256 -cnotmatch '\A[0-9a-f]{64}\z' -or
            -not [Guid]::TryParseExact($target.runId,'D',[ref]$runId) -or $runId -eq [Guid]::Empty) { throw 'Manifest target.' }
    } catch { throw 'Invalid or missing independently verified private QA target manifest (values suppressed).' }
}
try { [xml]$web = Get-Content -LiteralPath (Join-Path $root 'Web.config') -Raw } catch { throw 'Invalid root Web.config XML (value suppressed).' }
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
    if ($FunctionalQa) {
        $current = Get-Item -LiteralPath $root
        while ($current) {
            if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse points prohibited for functional QA root.' }
            $current = $current.Parent
        }
        $iisCache = $web.configuration.'system.webServer'.caching
        $aspCache = $web.configuration.'system.web'.caching.outputCache
        if ($iisCache.enabled -cne 'false' -or $iisCache.enableKernelCache -cne 'false' -or
            $aspCache.enableOutputCache -cne 'false' -or $aspCache.enableFragmentCache -cne 'false' -or
            $web.configuration.'system.web'.trace.enabled -cne 'false') {
            throw 'Functional QA requires IIS/kernel/ASP.NET output caching and tracing disabled.'
        }
        $sessionModule = $modules.SelectSingleNode("add[@name='Session']")
        $forms = $web.configuration.'system.web'.authentication.forms
        $cookies = $web.configuration.'system.web'.httpCookies
        if ($session.customProvider -cne 'SqlSessionStateProviderAsync' -or $session.cookieless -cne 'UseCookies' -or
            $session.cookieName -cne 'QA_ITEXAM_SESSION' -or $provider[0].UseInMemoryTable -cne 'false' -or
            $provider[0].type -cne 'Microsoft.AspNet.SessionState.SqlSessionStateProviderAsync, Microsoft.AspNet.SessionState.SqlSessionStateProviderAsync' -or
            $modules.runAllManagedModulesForAllRequests -cne 'true' -or -not $sessionModule -or
            -not $modules.SelectSingleNode("remove[@name='Session']") -or
            $sessionModule.type -cne 'Microsoft.AspNet.SessionState.SessionStateModuleAsync, Microsoft.AspNet.SessionState.SessionStateModule' -or
            $sessionModule.preCondition -cne 'integratedMode' -or
            $web.configuration.'system.web'.authentication.mode -cne 'Forms' -or $forms.name -cne '.ITEXAM_QA_AUTH' -or
            $forms.requireSSL -cne 'true' -or $forms.cookieless -cne 'UseCookies' -or $forms.loginUrl -cne '/Account/Login' -or
            $forms.protection -cne 'All' -or $forms.slidingExpiration -cne 'false' -or $forms.path -cne '/' -or
            $cookies.requireSSL -cne 'true' -or $cookies.httpOnlyCookies -cne 'true') {
            throw 'Functional QA requires verified all-managed gating, exact async SQL session, and dedicated secure cookies.'
        }
    }
}
try { [xml]$connections = Get-Content -LiteralPath (Join-Path $root 'App_Data\ITExamConfig\connectionStrings.config') -Raw } catch { throw 'Invalid QA SQL configuration XML (value suppressed).' }
$entries = @($connections.connectionStrings.add)
if ($entries.Count -ne 1 -or $entries[0].name -cne 'ItExamDbConnection' -or $entries[0].providerName -ne 'System.Data.SqlClient') { throw 'Expected exactly one named QA connection.' }
try { $builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$entries[0].connectionString) } catch { throw 'Invalid SQL configuration syntax (value suppressed).' }
if (-not $FunctionalQa) {
if ($builder.InitialCatalog -cne 'nhtuymh5_test_ai' -or [string]::IsNullOrWhiteSpace($builder.DataSource) -or $builder.AttachDBFilename -or $builder.FailoverPartner -or -not $builder.MultipleActiveResultSets -or $builder.PersistSecurityInfo) { throw 'Connection rejected: expected exact QA catalog, MARS=true and no attachment or failover.' }
}
if ($FunctionalQa -and ($builder.DataSource -cne $target.dataSource -or $builder.UserID -cne $target.login -or
    $builder.InitialCatalog -cne $target.catalog -or $builder.AttachDBFilename -or $builder.FailoverPartner -or
    -not $builder.MultipleActiveResultSets -or $builder.PersistSecurityInfo -or
    $builder.IntegratedSecurity -or -not $builder.TrustServerCertificate -or [string]::IsNullOrWhiteSpace($builder.Password))) {
    throw 'Functional QA connection rejected: exact scoped SQL host/login required.'
}
try { [xml]$mk = Get-Content -LiteralPath (Join-Path $root 'App_Data\ITExamConfig\machineKey.config') -Raw } catch { throw 'Invalid QA machine key XML (value suppressed).' }
if ($mk.machineKey.validationKey -notmatch '^[0-9A-Fa-f]{128}$' -or $mk.machineKey.decryptionKey -notmatch '^[0-9A-Fa-f]{64}$' -or
    $mk.machineKey.validation -ne 'HMACSHA256' -or $mk.machineKey.decryption -ne 'AES') { throw 'Expected dedicated generated QA machine key.' }
try { [xml]$app = Get-Content -LiteralPath (Join-Path $root 'AppSettings.config') -Raw } catch { throw 'Invalid QA AppSettings XML (value suppressed).' }
$settings = @{}
foreach ($item in $app.appSettings.add) { if ($settings.ContainsKey($item.key)) { throw 'Duplicate QA app setting.' }; $settings[$item.key] = [string]$item.value }
$expected = @{'GoogleDrive:ServiceAccountKeyPath'='~/App_Data/QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json';'GoogleEmail:ServiceAccountKeyPath'='~/App_Data/QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json'}
if ($IsolationSmoke -or $FunctionalQa) { $expected['QA:IsolationMode'] = 'true' }
if ($FunctionalQa) {
    $expected['QA:FunctionalMode'] = 'true'
    if ($settings['QA:FunctionalKeySha256'] -cnotmatch '\A[0-9a-f]{64}\z' -or
        $settings['QA:FunctionalUsername'] -cnotmatch '\Aqa_auth_[0-9a-f]{32}\z') { throw 'Functional QA requires a per-run digest and a synthetic username.' }
    [int]$fixtureId = 0
    if (-not [int]::TryParse([string]$settings['QA:FunctionalUserId'],[Globalization.NumberStyles]::None,[Globalization.CultureInfo]::InvariantCulture,[ref]$fixtureId) -or
        $fixtureId -le 0 -or $fixtureId.ToString([Globalization.CultureInfo]::InvariantCulture) -cne $settings['QA:FunctionalUserId']) { throw 'Functional QA requires exact positive synthetic fixture ID.' }
    try {
        $format = "yyyy-MM-dd'T'HH:mm:ss'Z'"
        $style = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
        $issued = [DateTime]::ParseExact($settings['QA:FunctionalIssuedUtc'], $format, [Globalization.CultureInfo]::InvariantCulture, $style)
        $expires = [DateTime]::ParseExact($settings['QA:FunctionalExpiresUtc'], $format, [Globalization.CultureInfo]::InvariantCulture, $style)
    } catch { throw 'Functional QA requires exact UTC issue and expiry times.' }
    $now = [DateTime]::UtcNow
    if ($issued -gt $now -or $expires -le $now -or $expires -le $issued -or ($expires - $issued).TotalMinutes -gt 5) {
        throw 'Functional QA run expired, not issued yet, or exceeds five minutes.'
    }
    foreach ($key in @('QA:FunctionalKeySha256','QA:FunctionalUsername','QA:FunctionalUserId','QA:FunctionalIssuedUtc','QA:FunctionalExpiresUtc')) {
        $expected[$key] = $settings[$key]
    }
}
if ($settings.Count -ne $expected.Count) { throw 'Unexpected QA app settings; choose the correct full, isolation smoke or functional QA mode.' }
foreach ($key in $expected.Keys) { if ($settings[$key] -cne $expected[$key]) { throw 'QA external-service settings rejected.' } }
foreach ($key in @('QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json','QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json','keys_sa.json','SA.json')) { if (Test-Path -LiteralPath (Join-Path $root "App_Data\$key")) { throw 'Unexpected Google key file in QA root.' } }
foreach ($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH')) { if ([Environment]::GetEnvironmentVariable($key)) { throw 'Inherited email key environment variable detected.' } }
if (-not (Test-Path -LiteralPath (Join-Path $root 'Views\Web.config'))) { throw 'Missing reviewed MVC Views configuration.' }
if ($IsolationSmoke) {
    Write-Host 'File checks PASS: exact QA SQL catalog, isolation smoke enabled, Session Off, explicit unavailable Google keys. No SQL connection performed. Verify effective IIS request gating, network isolation and protected file ACL separately.'
} elseif ($FunctionalQa) {
    Write-Host 'File checks PASS: exact scoped QA SQL, functional isolation/digest/expiry, all managed requests gated, dedicated secure cookies and async SQL session. No access key, username, SQL secret or connection printed; no network connection performed.'
} else {
    Write-Host 'File checks PASS: exact QA SQL catalog, SQL session same connection, explicit unavailable Google keys. No SQL connection performed. Verify effective IIS environment, SQL login scope, network isolation, schema and empty Drive jobs separately.'
}
