# Creates a deployment overlay from the clean Windows CI build. Never publishes or connects.
param([Parameter(Mandatory=$true)][string]$OutputDirectory,
      [Parameter(Mandatory=$true)][string]$SourceCommit)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:GITHUB_REF -notin @('refs/heads/refactor/technical-audit-phase-1','refs/heads/qa/functional-auth-gate-clean-20261226')) {
    throw 'QA artifact may only be built on the isolated audit CI branch.'
}
if ($SourceCommit -cne $env:GITHUB_SHA -or $SourceCommit -notmatch '^[0-9a-f]{40}$') { throw 'Source commit mismatch.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Package output must be a new directory.' }
if (-not $out.StartsWith([IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Output must be under RUNNER_TEMP.' }
$overlay = New-Item -ItemType Directory -Path (Join-Path $out 'site-overlay') -Force
$review = New-Item -ItemType Directory -Path (Join-Path $out 'review-only') -Force
function Copy-Overlay([string]$Relative) {
    if ($Relative -notmatch '^(Views\\|Content\\|Scripts\\|bin\\|Global\.asax$|favicon\.ico$)' -or $Relative -match '(^|\\)\.\.(\\|$)' -or
        $Relative -match '(?i)(^|\\)(Web\.config|AppSettings[^\\]*\.config|keys_sa\.json|SA\.json|connectionStrings\.config|machineKey\.config|qa-functional-target\.xml)$') {
        throw "Unexpected overlay entry: $Relative"
    }
    $src = Join-Path $repo $Relative
    $dest = Join-Path $overlay.FullName $Relative
    if (-not (Test-Path -LiteralPath $src -PathType Leaf)) { throw "Missing build or content file: $Relative" }
    New-Item -ItemType Directory -Path (Split-Path $dest -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $src -Destination $dest
}
[xml]$project = Get-Content -LiteralPath (Join-Path $repo 'itexam-v2.csproj') -Raw
$contents = $project.SelectNodes("//*[local-name()='Content'][@Include]")
foreach ($node in $contents) {
    $rel = $node.Include
    if (($rel -match '^(Views|Content|Scripts)\\' -or $rel -in @('Global.asax','favicon.ico')) -and $rel -notmatch '(?i)(^|\\)Web\.config$') {
        Copy-Overlay $rel
    }
}
$bin = Join-Path $repo 'bin'
foreach ($file in Get-ChildItem -LiteralPath $bin -Recurse -File) {
    # Runtime assemblies/compiler payload only; omit PDB, XML docs and arbitrary extras.
    if ($file.Extension -in @('.dll','.exe','.config','.rsp')) {
        $rel = $file.FullName.Substring($repo.Length+1)
        Copy-Overlay $rel
    }
}
foreach ($required in @('bin\itexam-v2.dll','bin\Newtonsoft.Json.dll','bin\EntityFramework.dll','bin\EntityFramework.SqlServer.dll','bin\roslyn\csc.exe','Global.asax','Views\Exam\TakeExam.cshtml','Views\Account\Login.cshtml','Views\Account\QaLoginSmoke.cshtml','Views\Account\QaLoginFunctional.cshtml','Views\Account\QaFunctionalSession.cshtml')) {
    if (-not (Test-Path -LiteralPath (Join-Path $overlay.FullName $required))) { throw "Missing required runtime file: $required" }
}
# Templates are deliberately outside the overlay and use a .txt suffix. Never deploy them automatically.
[xml]$web = Get-Content -LiteralPath (Join-Path $repo 'Web.config') -Raw
$web.configuration.'system.web'.compilation.SetAttribute('debug','false')
$web.configuration.'system.web'.customErrors.SetAttribute('mode','RemoteOnly')
$web.Save((Join-Path $review.FullName 'Web.config.review-template.txt'))
# Separate initial QA smoke configuration: no SQL session initialization; all managed requests gated.
# Never use this template for full QA or production.
[xml]$smokeWeb = $web.OuterXml
$session = $smokeWeb.configuration.'system.web'.sessionState
$session.SetAttribute('mode','Off')
$session.RemoveAttribute('customProvider')
$providers = $session.SelectSingleNode('providers')
if ($providers) { [void]$session.RemoveChild($providers) }
$modules = $smokeWeb.configuration.'system.webServer'.modules
$modules.SetAttribute('runAllManagedModulesForAllRequests','true')
$sessionAdd = $modules.SelectSingleNode("add[@name='Session']")
if ($sessionAdd) { [void]$modules.RemoveChild($sessionAdd) }
$smokeWeb.Save((Join-Path $review.FullName 'Web.config.qa-smoke.review-template.txt'))
# Authenticated synthetic-only QA is a separate reviewed template, never a production configuration.
[xml]$functionalWeb = $web.OuterXml
$functionalSystemWeb = $functionalWeb.configuration.'system.web'
$functionalSystemWeb.sessionState.SetAttribute('cookieName','QA_ITEXAM_SESSION')
$functionalWeb.configuration.'system.webServer'.modules.SetAttribute('runAllManagedModulesForAllRequests','true')
foreach ($tag in @('authentication','httpCookies','caching','trace')) {
    $previous = $functionalSystemWeb.SelectSingleNode($tag)
    if ($previous) { [void]$functionalSystemWeb.RemoveChild($previous) }
}
$authentication = $functionalWeb.CreateElement('authentication')
$authentication.SetAttribute('mode','Forms')
$forms = $functionalWeb.CreateElement('forms')
foreach ($pair in (@{
    name='.ITEXAM_QA_AUTH'; loginUrl='/Account/Login'; requireSSL='true'; cookieless='UseCookies';
    protection='All'; slidingExpiration='false'; path='/'
}).GetEnumerator()) { $forms.SetAttribute($pair.Key,$pair.Value) }
[void]$authentication.AppendChild($forms)
[void]$functionalSystemWeb.AppendChild($authentication)
$cookies = $functionalWeb.CreateElement('httpCookies')
$cookies.SetAttribute('requireSSL','true')
$cookies.SetAttribute('httpOnlyCookies','true')
[void]$functionalSystemWeb.AppendChild($cookies)
$aspCache = $functionalWeb.CreateElement('caching')
$outputCache = $functionalWeb.CreateElement('outputCache')
$outputCache.SetAttribute('enableOutputCache','false')
$outputCache.SetAttribute('enableFragmentCache','false')
[void]$aspCache.AppendChild($outputCache)
[void]$functionalSystemWeb.AppendChild($aspCache)
$trace = $functionalWeb.CreateElement('trace')
$trace.SetAttribute('enabled','false')
[void]$functionalSystemWeb.AppendChild($trace)
$server = $functionalWeb.configuration.'system.webServer'
$previousCache = $server.SelectSingleNode('caching')
if ($previousCache) { [void]$server.RemoveChild($previousCache) }
$iisCache = $functionalWeb.CreateElement('caching')
$iisCache.SetAttribute('enabled','false')
$iisCache.SetAttribute('enableKernelCache','false')
[void]$server.AppendChild($iisCache)
$functionalWeb.Save((Join-Path $review.FullName 'Web.config.qa-functional.review-template.txt'))
Copy-Item -LiteralPath (Join-Path $repo 'Views\Web.config') -Destination (Join-Path $review.FullName 'Views.Web.config.review-template.txt')
Copy-Item -LiteralPath (Join-Path $repo 'App_Data\config.xml') -Destination (Join-Path $review.FullName 'App_Data.config.xml.review-template.txt')
$settings = @'
<appSettings>
  <add key="GoogleDrive:ServiceAccountKeyPath" value="~/App_Data/QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json"/>
  <add key="GoogleEmail:ServiceAccountKeyPath" value="~/App_Data/QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json"/>
</appSettings>
'@
Set-Content -LiteralPath (Join-Path $review.FullName 'AppSettings.config.review-template.txt') -Value $settings -Encoding UTF8
$smokeSettings = $settings.Replace('<appSettings>',"<appSettings>`r`n  <add key=""QA:IsolationMode"" value=""true""/>")
Set-Content -LiteralPath (Join-Path $review.FullName 'AppSettings.config.qa-smoke.review-template.txt') -Value $smokeSettings -Encoding UTF8
# Placeholders deliberately fail closed until a reviewed per-run digest, UTC window and fixture are supplied.
$functionalSettings = @'
<appSettings>
  <add key="QA:IsolationMode" value="true"/>
  <add key="QA:FunctionalMode" value="true"/>
  <add key="QA:FunctionalKeySha256" value="REPLACE_WITH_SHA256_OF_RANDOM_32_BYTES"/>
  <add key="QA:FunctionalIssuedUtc" value="REPLACE_WITH_UTC_ISSUE"/>
  <add key="QA:FunctionalExpiresUtc" value="REPLACE_WITH_UTC_EXPIRY"/>
  <add key="QA:FunctionalUsername" value="REPLACE_WITH_SYNTHETIC_USERNAME"/>
  <add key="QA:FunctionalUserId" value="REPLACE_WITH_SYNTHETIC_ID"/>
  <add key="GoogleDrive:ServiceAccountKeyPath" value="~/App_Data/QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json"/>
  <add key="GoogleEmail:ServiceAccountKeyPath" value="~/App_Data/QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json"/>
</appSettings>
'@
Set-Content -LiteralPath (Join-Path $review.FullName 'AppSettings.config.qa-functional.review-template.txt') -Value $functionalSettings -Encoding UTF8
$targetTemplate = @'
<qaFunctionalTarget environment="isolated-qa" host="REPLACE_WITH_APPROVED_HOST" physicalRoot="REPLACE_WITH_APPROVED_ABSOLUTE_ROOT" dataSource="REPLACE_WITH_APPROVED_SQL_SOURCE" catalog="REPLACE_WITH_APPROVED_QA_DB" login="REPLACE_WITH_APPROVED_SQL_LOGIN" databaseUser="REPLACE_WITH_APPROVED_DATABASE_USER" originalLogin="REPLACE_WITH_APPROVED_ORIGINAL_LOGIN" serverName="REPLACE_WITH_APPROVED_SERVER_NAME" runId="REPLACE_WITH_RUN_GUID" nonceSha256="REPLACE_WITH_RUN_NONCE_DIGEST"/>
'@
Set-Content -LiteralPath (Join-Path $review.FullName 'qa-functional-target.xml.review-template.txt') -Value $targetTemplate -Encoding UTF8

Copy-Item -LiteralPath (Join-Path $repo 'tools\Test-QAConfig.ps1') -Destination $review.FullName
Copy-Item -LiteralPath (Join-Path $repo 'docs\qa-overlay-deploy.md') -Destination $review.FullName

# Validate both review templates using a temporary file-only fixture outside the artifact.
# No SQL connection is made: placeholder values only; this fixture is removed in finally.
$fixtureParent = Join-Path $env:RUNNER_TEMP ("qa-config-fixture-" + [Guid]::NewGuid().ToString('N'))
$fixture = Join-Path $fixtureParent 'QA_itexam'
try {
    New-Item -ItemType Directory -Path (Join-Path $fixture 'App_Data\ITExamConfig') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $fixture 'Views') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $review.FullName 'Views.Web.config.review-template.txt') -Destination (Join-Path $fixture 'Views\Web.config')
    '<connectionStrings><add name="ItExamDbConnection" providerName="System.Data.SqlClient" connectionString="Data Source=not-a-server.invalid;Initial Catalog=nhtuymh5_test_ai;Integrated Security=True;MultipleActiveResultSets=True;Persist Security Info=False"/></connectionStrings>' |
        Set-Content -LiteralPath (Join-Path $fixture 'App_Data\ITExamConfig\connectionStrings.config') -Encoding UTF8
    ('<machineKey validationKey="' + ('A' * 128) + '" decryptionKey="' + ('B' * 64) + '" validation="HMACSHA256" decryption="AES" />') |
        Set-Content -LiteralPath (Join-Path $fixture 'App_Data\ITExamConfig\machineKey.config') -Encoding UTF8
    function Set-FixtureConfig([string]$Suffix) {
        Copy-Item -LiteralPath (Join-Path $review.FullName ("Web.config" + $Suffix + ".review-template.txt")) -Destination (Join-Path $fixture 'Web.config') -Force
        Copy-Item -LiteralPath (Join-Path $review.FullName ("AppSettings.config" + $Suffix + ".review-template.txt")) -Destination (Join-Path $fixture 'AppSettings.config') -Force
    }
    function Assert-ConfigRejects([bool]$Smoke, [bool]$Functional = $false) {
        $rejected = $false
        try { & (Join-Path $review.FullName 'Test-QAConfig.ps1') -SiteRoot $fixture -IsolationSmoke:$Smoke -FunctionalQa:$Functional }
        catch { $rejected = $true }
        if (-not $rejected) { throw 'File-only QA config fixture accepted the wrong isolation/session mode.' }
    }
    Set-FixtureConfig ''
    & (Join-Path $review.FullName 'Test-QAConfig.ps1') -SiteRoot $fixture
    Assert-ConfigRejects $true
    Set-FixtureConfig '.qa-smoke'
    & (Join-Path $review.FullName 'Test-QAConfig.ps1') -SiteRoot $fixture -IsolationSmoke
    Assert-ConfigRejects $false
    (Get-Content -LiteralPath (Join-Path $fixture 'AppSettings.config') -Raw).Replace('value="true"', 'value="false"') |
        Set-Content -LiteralPath (Join-Path $fixture 'AppSettings.config') -Encoding UTF8
    Assert-ConfigRejects $true
    Set-FixtureConfig '.qa-functional'
    Assert-ConfigRejects $false $true
    # Never connects: only the synthetic local file fixture needs runtime-guard-compatible fields.
    '<connectionStrings><add name="ItExamDbConnection" providerName="System.Data.SqlClient" connectionString="Data Source=sql.example.invalid;Initial Catalog=DisposableQaFixture;User ID=fixture_login;Password=test-not-a-secret;TrustServerCertificate=True;MultipleActiveResultSets=True;Persist Security Info=False"/></connectionStrings>' |
        Set-Content -LiteralPath (Join-Path $fixture 'App_Data\ITExamConfig\connectionStrings.config') -Encoding UTF8
    $now = [DateTime]::UtcNow
    $issued = $now.AddSeconds(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",[Globalization.CultureInfo]::InvariantCulture)
    $expires = $now.AddMinutes(3).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",[Globalization.CultureInfo]::InvariantCulture)
    $fixtureFunctional = $functionalSettings.Replace('REPLACE_WITH_SHA256_OF_RANDOM_32_BYTES',('c' * 64))
    $fixtureFunctional = $fixtureFunctional.Replace('REPLACE_WITH_UTC_ISSUE',$issued)
    $fixtureFunctional = $fixtureFunctional.Replace('REPLACE_WITH_UTC_EXPIRY',$expires)
    $fixtureFunctional = $fixtureFunctional.Replace('REPLACE_WITH_SYNTHETIC_USERNAME',('qa_auth_' + ('a' * 32)))
    $fixtureFunctional = $fixtureFunctional.Replace('REPLACE_WITH_SYNTHETIC_ID','123')
    [xml]$fixtureTarget = $targetTemplate
    foreach ($entry in (@{
        host='qa.example.invalid'; physicalRoot=$fixture; dataSource='sql.example.invalid'; catalog='DisposableQaFixture';
        login='fixture_login'; databaseUser='fixture_user'; originalLogin='fixture_login'; serverName='fixture_server';
        runId=[Guid]::NewGuid().ToString('D'); nonceSha256=('d' * 64)
    }).GetEnumerator()) { $fixtureTarget.DocumentElement.SetAttribute($entry.Key,$entry.Value) }
    $fixtureTarget.Save((Join-Path $fixture 'App_Data\ITExamConfig\qa-functional-target.xml'))
    $fixtureFunctional | Set-Content -LiteralPath (Join-Path $fixture 'AppSettings.config') -Encoding UTF8
    & (Join-Path $review.FullName 'Test-QAConfig.ps1') -SiteRoot $fixture -FunctionalQa
    Assert-ConfigRejects $false
    Assert-ConfigRejects $true
    $fixtureTarget.DocumentElement.SetAttribute('catalog','WrongDisposableFixture')
    $fixtureTarget.Save((Join-Path $fixture 'App_Data\ITExamConfig\qa-functional-target.xml'))
    Assert-ConfigRejects $false $true
    $fixtureTarget.DocumentElement.SetAttribute('catalog','DisposableQaFixture')
    $fixtureTarget.Save((Join-Path $fixture 'App_Data\ITExamConfig\qa-functional-target.xml'))
    [xml]$badCache = Get-Content -LiteralPath (Join-Path $fixture 'Web.config') -Raw
    $badCache.configuration.'system.webServer'.caching.SetAttribute('enableKernelCache','true')
    $badCache.Save((Join-Path $fixture 'Web.config'))
    Assert-ConfigRejects $false $true
    Set-FixtureConfig '.qa-functional'
    $fixtureFunctional.Replace($expires,$issued) |
        Set-Content -LiteralPath (Join-Path $fixture 'AppSettings.config') -Encoding UTF8
    Assert-ConfigRejects $false $true
    Write-Host 'PASS: full, isolation-smoke and functional QA config checks; wrong/placeholder/expired modes rejected in local file-only fixtures.'
}
finally { if (Test-Path -LiteralPath $fixtureParent) { Remove-Item -LiteralPath $fixtureParent -Recurse -Force } }

# Verify final inventory has no root/server config, App_Data, credentials or SQL backup.
$entries = @(Get-ChildItem -LiteralPath $overlay.FullName -Recurse -File)
foreach ($file in $entries) {
    $rel = $file.FullName.Substring($overlay.FullName.Length+1)
    if ($rel -match '(?i)(^|\\)(App_Data|Web\.config|AppSettings[^\\]*\.config|keys_sa\.json|SA\.json|connectionStrings\.config|machineKey\.config|qa-functional-target\.xml)$' -or $file.Extension -in @('.sql','.bak','.mdf','.ldf','.pfx','.pem','.key')) { throw "Private file in overlay: $rel" }
    if ($file.Extension -eq '.config' -and (Get-Content -LiteralPath $file.FullName -Raw) -match '(?i)BEGIN PRIVATE KEY|connectionString\s*=\s*"[^"]*(password|pwd)\s*=|private_key\s*[:=]') { throw "Potential secret in compiler configuration: $rel" }
}
$inventory = @(Get-ChildItem -LiteralPath $out -Recurse -File | Sort-Object FullName | ForEach-Object {
    [pscustomobject]@{path=$_.FullName.Substring($out.Length+1).Replace('\','/');bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
})
[pscustomobject]@{source_commit=$SourceCommit;source_tree_verified_baseline=$SourceCommit;run_id=$env:GITHUB_RUN_ID;run_attempt=$env:GITHUB_RUN_ATTEMPT;overlay_file_count=$entries.Count;files=$inventory} |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'manifest.json') -Encoding UTF8
Write-Host "QA overlay ready: $($entries.Count) files; root/server configuration excluded; no deployment performed."
