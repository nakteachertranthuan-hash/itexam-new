# Only static, pinned public CI SQL bytes. No execution, no database access.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'nakteachertranthuan-hash/itexam-new' -or $env:GITHUB_REF -cne 'refs/heads/lab/itexam-ci-login-pinned-schema' -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Disposable pinned schema diagnostic branch only.'}
$stage='source pin';$api=$null;$download=$null
$source='d25f2f37d031e92011a71a38c785360e9e640c34'
$zipHash='313cf7770cbc306eee7fc8fce8143432280912e689684344ca114a920fb61350'
$manifestHash='e1f3609a8cea81e2bd2f387aad7f63cf0ea682f8e16e45aac00042bc6373235d'
$sqlHash='6394825c0bbef62eb02bc1ac0fd6c17657106cbb03950a597f9c6bf3f52b3dba'
$idsHash='bd7bc2f77733ef72beb395f8dfe90ed8b2986a93132b7d96fcd0cb3af6f67388'
$archiveBytes=752078;$sqlBytes=1286378
function Require($ok,[string]$reason){if(-not $ok){throw $reason}}
function HashBytes([byte[]]$b){$sha=[Security.Cryptography.SHA256]::Create();try{return [BitConverter]::ToString($sha.ComputeHash($b)).Replace('-','').ToLowerInvariant()}finally{$sha.Dispose()}}
function ReadBounded([IO.Stream]$stream,[long]$limit){
 Require ($limit -gt 0 -and $limit -le 2097152) 'Read limit invalid.'
 $m=New-Object IO.MemoryStream
 try {
  $buf=New-Object byte[] 16384
  while(($n=$stream.Read($buf,0,$buf.Length)) -gt 0){
   Require ($m.Length+$n -le $limit) 'Bounded read exceeded.'
   $m.Write($buf,0,$n)
  }
  return ,$m.ToArray()
 }finally{$m.Dispose()}
}
function ReadEntry($entry,[long]$limit){
 Require ($entry -and $entry.Length -gt 0 -and $entry.Length -le $limit) 'Archive entry length invalid.'
 $stream=$entry.Open()
 try{return ,([byte[]](ReadBounded $stream $limit))}finally{$stream.Dispose()}
}
function SafeText([byte[]]$b){return [Text.Encoding]::UTF8.GetString($b).TrimStart([char[]]@([char]0xFEFF))}
try{
 $repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
 Require ((& git -C $repo rev-parse HEAD).Trim() -ceq $env:GITHUB_SHA) 'Checkout mismatch.'
 $origin=(& git -C $repo remote get-url origin).Trim()
 Require ($origin -cmatch '^https://github\.com/nakteachertranthuan-hash/itexam-new(?:\.git)?$') 'Origin mismatch.'
 & git -C $repo fetch --no-tags --depth=1 origin $source
 Require ($LASTEXITCODE -eq 0 -and (& git -C $repo rev-parse FETCH_HEAD).Trim() -ceq $source) 'Pinned source fetch failed.'
 $changed=@(& git -C $repo diff --name-only $source HEAD --)
 Require ($LASTEXITCODE -eq 0) 'Source diff failed.'
 # Exact path allowlist reviewed by connector compare against artifact commit. No app or migration changes.
 $allowedChanges=@(
 '.github/workflows/itexam-ci-login-diagnostic.yml','.github/workflows/itexam-ephemeral-iis-load.yml',
 'docs/practice-drive-queue-deploy.md','docs/technical-audit-phase-1-deploy.md','docs/technical-debt-log.md',
 'loadtest/ci_login_state.py','loadtest/ci_sql.py','loadtest/ci_sql_probe.py','loadtest/reconcile.py','loadtest/seed.py','loadtest/test_ci_sql_auth.py',
 'tools/CiLoginDiagnostic.cs','tools/Invoke-CiIisLoadLab.ps1','tools/Invoke-CiIisLoginDiagnostic.ps1',
 'tools/Probe-CiEfExists.cs','tools/QaMigrationScripts.cs','tools/Get-CiPinnedSchema.ps1'
 )
 Require ($changed.Count -eq $allowedChanges.Count -and @($changed|Where-Object{$_ -cnotin $allowedChanges}).Count -eq 0) 'Source differs outside reviewed diagnostic-only paths.'
 Write-Host 'PASS source pin: artifact build and current checkout differ only in reviewed documentation/diagnostic tooling paths.'
 $stage='artifact metadata'
 Require (-not [string]::IsNullOrWhiteSpace($env:CI_SCHEMA_TOKEN)) 'Read-only step token unavailable.'
 Add-Type -AssemblyName System.Net.Http
 Add-Type -AssemblyName System.IO.Compression
 $handler=[System.Net.Http.HttpClientHandler]::new();$handler.AllowAutoRedirect=$false
 $api=[System.Net.Http.HttpClient]::new($handler);$api.Timeout=[TimeSpan]::FromSeconds(60)
 $api.DefaultRequestHeaders.UserAgent.ParseAdd('ITExam-CI-pinned-schema')
 $api.DefaultRequestHeaders.Accept.ParseAdd('application/vnd.github+json')
 [void]$api.DefaultRequestHeaders.TryAddWithoutValidation('X-GitHub-Api-Version','2022-11-28')
 $api.DefaultRequestHeaders.Authorization=[System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$env:CI_SCHEMA_TOKEN)
 $uri='https://api.github.com/repos/nakteachertranthuan-hash/itexam-new/actions/artifacts/17891547233'
 $metadataResponse=$api.GetAsync($uri).GetAwaiter().GetResult()
 try{
  Require ([int]$metadataResponse.StatusCode -eq 200) 'Artifact metadata status mismatch.'
  $meta=$metadataResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult()|ConvertFrom-Json
 }finally{$metadataResponse.Dispose()}
 Require ($meta.id -eq 17891547233 -and $meta.name -ceq 'itexam-qa-sql-tools' -and $meta.size_in_bytes -eq $archiveBytes -and -not $meta.expired -and $meta.digest -ceq "sha256:$zipHash" -and $meta.workflow_run.id -eq 51895311601 -and $meta.workflow_run.head_sha -ceq $source -and $meta.workflow_run.head_branch -ceq 'refactor/technical-audit-phase-1') 'Artifact metadata pin mismatch.'
 Write-Host 'PASS exact artifact/run/head/digest metadata.'
 $stage='artifact signed redirect and archive bytes'
 $redirect=$api.GetAsync("$uri/zip",[System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
 try{
  Require ([int]$redirect.StatusCode -eq 302 -and $redirect.Headers.Location -ne $null) 'Expected signed artifact redirect.'
  $location=$redirect.Headers.Location
  Require ($location.IsAbsoluteUri -and $location.Scheme -ceq 'https' -and $location.Port -eq 443 -and $location.UserInfo.Length -eq 0 -and ($location.Host.EndsWith('.blob.core.windows.net',[StringComparison]::OrdinalIgnoreCase) -or $location.Host.EndsWith('.actions.githubusercontent.com',[StringComparison]::OrdinalIgnoreCase) -or $location.Host.EndsWith('.githubusercontent.com',[StringComparison]::OrdinalIgnoreCase))) 'Signed artifact storage host refused.'
 }finally{$redirect.Dispose()}
 $api.DefaultRequestHeaders.Authorization=$null;$api.Dispose();$api=$null
 [Environment]::SetEnvironmentVariable('CI_SCHEMA_TOKEN',$null,'Process')
 # A distinct unauthenticated client; no Authorization header crosses to signed storage.
 $downloadHandler=[System.Net.Http.HttpClientHandler]::new();$downloadHandler.AllowAutoRedirect=$false
 $download=[System.Net.Http.HttpClient]::new($downloadHandler);$download.Timeout=[TimeSpan]::FromSeconds(90)
 Require ($null -eq $download.DefaultRequestHeaders.Authorization) 'Unexpected download authentication.'
 $zipResponse=$download.GetAsync($location,[System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
 try{
  Require ([int]$zipResponse.StatusCode -eq 200) 'Signed artifact download status mismatch.'
  $stream=$zipResponse.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
  try{[byte[]]$archive=ReadBounded $stream $archiveBytes}finally{$stream.Dispose()}
 }finally{$zipResponse.Dispose()}
 $location=$null;$download.Dispose();$download=$null
 Require ($archive.Length -eq $archiveBytes -and (HashBytes $archive) -ceq $zipHash) 'Pinned archive byte/hash mismatch.'
 Write-Host 'PASS exact archive SHA256 and size; no ZIP file written.'
 $stage='manifest, file set and all per-file hashes'
 $memory=[IO.MemoryStream]::new($archive,$false)
 $zip=[IO.Compression.ZipArchive]::new($memory,[IO.Compression.ZipArchiveMode]::Read,$false)
 try{
  $expected=@('QaSqlDiagnostics.exe','full-schema-REVIEW-ONLY.sql','phase1-incremental-REVIEW-ONLY.sql','migration-ids.txt','guarded-40-to-42-REVIEW-ONLY.sql','TestQaGuardedMigration.cs','QaSqlDiagnostics.cs','qa-sql-diagnostics.sql','QaMigrationScripts.cs','qa-sql-tools.md')
  $names=@($zip.Entries|ForEach-Object{$_.FullName})
  Require ($names.Count -eq 11 -and @($names|Sort-Object -Unique).Count -eq 11 -and @($names|Where-Object{$_ -cnotin ($expected+@('manifest.json'))}).Count -eq 0) 'Archive file set mismatch.'
  [byte[]]$manifest=ReadEntry ($zip.GetEntry('manifest.json')) 65536
  Require ((HashBytes $manifest) -ceq $manifestHash) 'Pinned manifest SHA mismatch.'
  $parsed=(SafeText $manifest)|ConvertFrom-Json;$records=@($parsed|ForEach-Object{$_})
  Require ($records.Count -eq 10 -and @($records.name|Sort-Object -Unique).Count -eq 10 -and @($records|Where-Object{$_.name -cnotin $expected}).Count -eq 0) 'Manifest file list mismatch.'
  $sql=$null;$ids=$null
  foreach($record in $records){
   Require ($record.sha256 -cmatch '^[a-f0-9]{64}$' -and [long]$record.bytes -gt 0 -and [long]$record.bytes -le 2097152) 'Manifest entry bounds invalid.'
   $entry=$zip.GetEntry([string]$record.name)
   Require ($entry -and $entry.Length -eq [long]$record.bytes) 'Manifest entry length mismatch.'
   [byte[]]$bytes=ReadEntry $entry ([long]$record.bytes)
   Require ($bytes.Length -eq [long]$record.bytes -and (HashBytes $bytes) -ceq $record.sha256) 'Manifest file hash mismatch.'
   # Hash all files in memory, extract only approved static text below.
   if($record.name -ceq 'full-schema-REVIEW-ONLY.sql'){$sql=$bytes}
   if($record.name -ceq 'migration-ids.txt'){$ids=$bytes}
   $bytes=$null
  }
 }finally{$zip.Dispose();$memory.Dispose();$archive=$null}
 Require ($sql -and $ids -and $sql.Length -eq $sqlBytes -and (HashBytes $sql) -ceq $sqlHash -and (HashBytes $ids) -ceq $idsHash) 'Static schema/IDs pin mismatch.'
 Write-Host 'PASS manifest SHA256, exact 10 files plus manifest, all per-file hash/size checks; no executable extracted.'
 $stage='reviewed SQL safety and 42 migration IDs'
 $raw=SafeText $sql;$idList=@((SafeText $ids)-split '\r?\n'|Where-Object{$_})
 Require ($idList.Count -eq 42 -and @($idList|Sort-Object -Unique).Count -eq 42 -and $idList[0] -ceq '202611130411486_InitialItExamV2Schema' -and $idList[-1] -ceq '202612250000000_AddExamResultPolicyAndAnswerRevision' -and @($idList|Where-Object{$_ -cnotmatch '^[0-9]{15}_[A-Za-z0-9_]+$' -or -not $raw.Contains($_)}).Count -eq 0) 'Migration ID list mismatch.'
 Require ($raw -notmatch '(?im)^\s*(USE\s+|(?:CREATE|DROP|ALTER)\s+(?:DATABASE|LOGIN|CREDENTIAL|SERVER ROLE|ENDPOINT)\b|BACKUP\s+|RESTORE\s+|:|!|GO\s+[0-9]+)|xp_cmdshell|sp_execute_external_script|OPENROWSET\s*\(|OPENQUERY\s*\(|sp_addlinkedserver|sp_configure|nhtuymh5_|file://|[A-Za-z]:\\') 'Unsafe schema content.'
 Require ($raw -notmatch '(?i)\b(STRING_AGG|TRANSLATE|CONCAT_WS|TRIM)\s*\(|CREATE\s+OR\s+ALTER') 'SQL 2016 compatibility review required.'
 $destination=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-ci-pinned-schema'
 Require (-not (Test-Path -LiteralPath $destination)) 'Pinned SQL destination must be fresh.'
 New-Item -ItemType Directory -Path $destination|Out-Null
 [IO.File]::WriteAllBytes((Join-Path $destination 'full-schema-REVIEW-ONLY.sql'),$sql)
 [IO.File]::WriteAllBytes((Join-Path $destination 'migration-ids.txt'),$ids)
 [IO.File]::WriteAllBytes((Join-Path $destination 'manifest.json'),$manifest)
 Write-Host 'PASS pinned static 0-to-42 SQL, 42 exact reviewed IDs and static checks; only SQL/IDs/manifest written, no execution.'
}catch{
 Write-Host "Pinned schema prefetch STOP stage=$stage line=$($_.InvocationInfo.ScriptLineNumber) type=$($_.Exception.GetType().Name)."
 throw 'Pinned schema prefetch stopped; sensitive error details suppressed.'
}finally{
 if($api){$api.DefaultRequestHeaders.Authorization=$null;$api.Dispose()}
 if($download){$download.Dispose()}
 [Environment]::SetEnvironmentVariable('CI_SCHEMA_TOKEN',$null,'Process')
}
