# Exact independently built combined-candidate runtime, read-only public CI artifact.
# Review-only files are verified but never extracted/executed. No credentials or deployment.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'nakteachertranthuan-hash/itexam-new' -or $env:GITHUB_REF -cne 'refs/heads/lab/itexam-combined-profile150' -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Disposable pinned candidate runtime branch only.'}
$stage='source and schema identity pin';$api=$null;$download=$null
$candidate='9e38ed7f3d2efc25d0a382beafcefce08198717f'
$parent='05f53a1d39a467cbe76424cff2cbbfef9a817f5a'
$schemaSource='d25f2f37d031e92011a71a38c785360e9e640c34'
$zipHash='8aa4e1ce218b9b94660b583fb5b8a40953c2fa2a44e5c693b95064ba906bd7a5'
$manifestHash='4193948f3e4a452d5a2e9df0d1db998c32acefc64cb96324d140981432828f7c'
$dllHash='1ffd7e254d3a14dc550b0acf2670c97049811d10731b0348a6cf33e3e38e0c5a'
$archiveBytes=21539088;$manifestBytes=99396;$dllBytes=3050496
function Require($ok,[string]$reason){if(-not $ok){throw $reason}}
function HashBytes([byte[]]$b){$sha=[Security.Cryptography.SHA256]::Create();try{return [BitConverter]::ToString($sha.ComputeHash($b)).Replace('-','').ToLowerInvariant()}finally{$sha.Dispose()}}
function ReadBounded([IO.Stream]$stream,[long]$limit){
 Require ($limit -gt 0 -and $limit -le 23000000) 'Read limit invalid.'
 $m=New-Object IO.MemoryStream
 try{
  $buf=New-Object byte[] 65536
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
function VerifyChangeSet([string]$from,[string]$to,[string[]]$expected){
 $changed=@(& git -C $repo diff --name-only $from $to --)
 Require ($LASTEXITCODE -eq 0 -and $changed.Count -eq $expected.Count -and @($changed|Where-Object{$_ -cnotin $expected}).Count -eq 0) 'Exact candidate source diff mismatch.'
}
try{
 $repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
 Require ((& git -C $repo rev-parse HEAD).Trim() -ceq $env:GITHUB_SHA) 'Checkout mismatch.'
 $origin=(& git -C $repo remote get-url origin).Trim()
 Require ($origin -cmatch '^https://github\.com/nakteachertranthuan-hash/itexam-new(?:\.git)?$') 'Origin mismatch.'
 foreach($ref in @($candidate,$parent,$schemaSource)){
  & git -C $repo fetch --no-tags --depth=1 origin $ref
  Require ($LASTEXITCODE -eq 0 -and (& git -C $repo rev-parse FETCH_HEAD).Trim() -ceq $ref) 'Exact candidate/source fetch failed.'
 }
 $parents=@(& git -C $repo cat-file -p $candidate|Where-Object{$_ -cmatch '^parent [a-f0-9]{40}$'})
 Require ($LASTEXITCODE -eq 0 -and $parents.Count -eq 1 -and $parents[0] -ceq "parent $parent") 'Candidate parent mismatch.'
 $reviewed=@('.github/workflows/technical-audit-windows.yml','Controllers/ExamController.cs','Filters/CustomAuthAttribute.cs','Services/Exams/ExamWorkflowService.cs','itexam-v2.Tests/ActiveExamAttemptTests.cs','itexam-v2.Tests/ExamVersionPinningTests.cs','itexam-v2.Tests/PresenceCommandTests.cs','tools/New-QAOverlay.ps1')
 VerifyChangeSet $parent $candidate $reviewed
 VerifyChangeSet $schemaSource $candidate ($reviewed+@('docs/exam-time-migration-plan.md','docs/practice-drive-queue-deploy.md','docs/technical-audit-phase-1-deploy.md','docs/technical-debt-log.md','tools/qa-utc-provenance-readonly.sql'))
 $objects=@{'Data'='03e8dc29408a5a3032377a7dbf01f3f27cae092d';'Migrations'='8b14992609fcf5d2ab26439c5ee085bd8378664c';'Models'='3419fcf5d585f4b2de8c52c13fff6e93d1d04812';'Web.config'='66151bab7037846c5965609bbfba46bc9e098085';'Views/Web.config'='cd6c32f49b1ef2016afeb075aea26589584c56eb';'Resources/logo.png'='d05b91b91d43e6d5af77ffda428df39537f46486'}
 foreach($name in $objects.Keys){
  foreach($ref in @($candidate,$schemaSource,'HEAD')){
   $obj=(& git -C $repo rev-parse "$($ref):$name").Trim()
   Require ($LASTEXITCODE -eq 0 -and $obj -ceq $objects[$name]) 'Schema/config/static asset object pin mismatch.'
  }
 }
 Write-Host 'PASS exact candidate parent and 8 reviewed paths; schema source diff exact 13 paths; identical Data/Models/Migrations and reviewed config/static assets.'
 $stage='artifact metadata'
 Require (-not [string]::IsNullOrWhiteSpace($env:CI_RUNTIME_TOKEN)) 'Read-only step token unavailable.'
 Add-Type -AssemblyName System.Net.Http
 Add-Type -AssemblyName System.IO.Compression
 $handler=[System.Net.Http.HttpClientHandler]::new();$handler.AllowAutoRedirect=$false
 $api=[System.Net.Http.HttpClient]::new($handler);$api.Timeout=[TimeSpan]::FromSeconds(60)
 $api.DefaultRequestHeaders.UserAgent.ParseAdd('ITExam-CI-pinned-runtime')
 $api.DefaultRequestHeaders.Accept.ParseAdd('application/vnd.github+json')
 [void]$api.DefaultRequestHeaders.TryAddWithoutValidation('X-GitHub-Api-Version','2022-11-28')
 $api.DefaultRequestHeaders.Authorization=[System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$env:CI_RUNTIME_TOKEN)
 $uri='https://api.github.com/repos/nakteachertranthuan-hash/itexam-new/actions/artifacts/17898699500'
 $metadataResponse=$api.GetAsync($uri).GetAwaiter().GetResult()
 try{
  Require ([int]$metadataResponse.StatusCode -eq 200) 'Artifact metadata status mismatch.'
  $meta=$metadataResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult()|ConvertFrom-Json
 }finally{$metadataResponse.Dispose()}
 Require ($meta.id -eq 17898699500 -and $meta.name -ceq 'itexam-qa-overlay' -and $meta.size_in_bytes -eq $archiveBytes -and -not $meta.expired -and $meta.digest -ceq "sha256:$zipHash" -and $meta.workflow_run.repository_id -eq 1471092931 -and $meta.workflow_run.head_repository_id -eq 1471092931 -and $meta.workflow_run.id -eq 51914941602 -and $meta.workflow_run.head_sha -ceq $candidate -and $meta.workflow_run.head_branch -ceq 'perf/submit-combined-review-20261226') 'Artifact metadata pin mismatch.'
 Write-Host 'PASS exact artifact/run/head/digest metadata.'
 $stage='artifact signed redirect and archive bytes'
 $redirect=$api.GetAsync("$uri/zip",[System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
 try{
  Require ([int]$redirect.StatusCode -eq 302 -and $redirect.Headers.Location -ne $null) 'Expected signed artifact redirect.'
  $location=$redirect.Headers.Location
  Require ($location.IsAbsoluteUri -and $location.Scheme -ceq 'https' -and $location.Port -eq 443 -and $location.UserInfo.Length -eq 0 -and ($location.Host.EndsWith('.blob.core.windows.net',[StringComparison]::OrdinalIgnoreCase) -or $location.Host.EndsWith('.actions.githubusercontent.com',[StringComparison]::OrdinalIgnoreCase) -or $location.Host.EndsWith('.githubusercontent.com',[StringComparison]::OrdinalIgnoreCase))) 'Signed artifact storage host refused.'
 }finally{$redirect.Dispose()}
 $api.DefaultRequestHeaders.Authorization=$null;$api.Dispose();$api=$null
 [Environment]::SetEnvironmentVariable('CI_RUNTIME_TOKEN',$null,'Process')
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
 $stage='candidate manifest and exact full artifact file set'
 $memory=[IO.MemoryStream]::new($archive,$false)
 $zip=[IO.Compression.ZipArchive]::new($memory,[IO.Compression.ZipArchiveMode]::Read,$false)
 try{
  $names=@($zip.Entries|ForEach-Object{$_.FullName})
  Require ($names.Count -eq 365 -and @($names|Sort-Object -Unique).Count -eq 365) 'Archive file count or case collision.'
  [byte[]]$manifest=ReadEntry ($zip.GetEntry('manifest.json')) $manifestBytes
  Require ($manifest.Length -eq $manifestBytes -and (HashBytes $manifest) -ceq $manifestHash) 'Exact runtime manifest SHA or size mismatch.'
  $parsed=(SafeText $manifest)|ConvertFrom-Json
  Require ($parsed.source_commit -ceq $candidate -and $parsed.source_tree_verified_baseline -ceq $candidate -and [string]$parsed.run_id -ceq '51914941602' -and [string]$parsed.run_attempt -ceq '1' -and $parsed.overlay_file_count -eq 356) 'Manifest provenance mismatch.'
  $records=@($parsed.files)
  $paths=@($records|ForEach-Object{[string]$_.path})
  Require ($records.Count -eq 364 -and @($paths|Sort-Object -Unique).Count -eq 364 -and @($names|Where-Object{$_ -cnotin ($paths+@('manifest.json'))}).Count -eq 0 -and @($paths|Where-Object{$_ -cnotin $names}).Count -eq 0) 'Manifest exact file set mismatch.'
  $overlay=@($records|Where-Object{$_.path -clike 'site-overlay/*'})
  $review=@($records|Where-Object{$_.path -clike 'review-only/*'})
  $reviewNames=@('review-only/App_Data.config.xml.review-template.txt','review-only/AppSettings.config.qa-smoke.review-template.txt','review-only/AppSettings.config.review-template.txt','review-only/qa-overlay-deploy.md','review-only/Test-QAConfig.ps1','review-only/Views.Web.config.review-template.txt','review-only/Web.config.qa-smoke.review-template.txt','review-only/Web.config.review-template.txt')
  Require ($overlay.Count -eq 356 -and $review.Count -eq 8 -and @($review|Where-Object{$_.path -cnotin $reviewNames}).Count -eq 0) 'Overlay/review-only file set mismatch.'
  $total=0L
  foreach($rec in $records){
   $name=[string]$rec.path
   Require ($name -cmatch '^[A-Za-z0-9_. /()@+\-]+$' -and $name -notmatch '(^|/)(?:\.|\.\.)(?:/|$)|//|[ .](?:/|$)' -and $name.Length -le 100 -and $rec.sha256 -cmatch '^[a-f0-9]{64}$' -and [long]$rec.bytes -gt 0 -and [long]$rec.bytes -le 7000000) 'Artifact path or entry bounds invalid.'
   if($name -clike 'site-overlay/*'){
    Require ($name -cmatch '^site-overlay/(?:(?:bin|Views|Content|Scripts)/.+|Global\.asax|favicon\.ico)$' -and $name -notmatch '(^|/)(?:App_Data|AppSettings\.config|connectionStrings\.config|machineKey\.config|Web\.config|key_SA\.json)(?:/|$)') 'Unapproved overlay root or private config refused.'
   }
   $entry=$zip.GetEntry($name)
   Require ($entry -and $entry.Length -eq [long]$rec.bytes) 'Manifest entry length mismatch.'
   [byte[]]$bytes=ReadEntry $entry ([long]$rec.bytes)
   Require ($bytes.Length -eq [long]$rec.bytes -and (HashBytes $bytes) -ceq $rec.sha256) 'Manifest file hash mismatch.'
   $total+=$bytes.Length;$bytes=$null
  }
  Require ($total -eq 64913810) 'Artifact total verified byte count mismatch.'
  $dll=@($overlay|Where-Object{$_.path -ceq 'site-overlay/bin/itexam-v2.dll'})
  Require ($dll.Count -eq 1 -and $dll[0].bytes -eq $dllBytes -and $dll[0].sha256 -ceq $dllHash) 'Exact candidate DLL pin mismatch.'
  Write-Host 'PASS exact 364 manifest file hashes/sizes and ZIP set, 356 overlay files, 8 review-only, exact candidate DLL.'
  $stage='fresh verified overlay extraction'
  $destination=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-ci-pinned-runtime'
  Require (-not (Test-Path -LiteralPath $destination)) 'Pinned runtime destination must be fresh.'
  New-Item -ItemType Directory -Path $destination|Out-Null
  $prefix=[IO.Path]::GetFullPath($destination).TrimEnd('\')+'\'
  foreach($rec in $overlay){
   $path=[IO.Path]::GetFullPath((Join-Path $destination ([string]$rec.path).Replace('/','\')))
   Require ($path.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -and -not (Test-Path -LiteralPath $path)) 'Fresh extraction path scope mismatch.'
   $dir=Split-Path -Parent $path;New-Item -ItemType Directory -Path $dir -Force|Out-Null
   [byte[]]$bytes=ReadEntry ($zip.GetEntry([string]$rec.path)) ([long]$rec.bytes)
   Require ((HashBytes $bytes) -ceq $rec.sha256) 'Extraction content hash mismatch.'
   [IO.File]::WriteAllBytes($path,$bytes);$bytes=$null
  }
  [IO.File]::WriteAllBytes((Join-Path $destination 'manifest.json'),$manifest)
  Require (@(Get-ChildItem -LiteralPath (Join-Path $destination 'site-overlay') -Recurse -File -Force).Count -eq 356 -and (Get-FileHash -LiteralPath (Join-Path $destination 'site-overlay\bin\itexam-v2.dll') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $dllHash) 'Extracted overlay count or DLL hash mismatch.'
  Write-Host 'PASS only verified candidate overlay materialized; review-only files not extracted; no runtime execution or credentials.'
 }finally{$zip.Dispose();$memory.Dispose();$archive=$null}
}catch{
 Write-Host "Pinned runtime prefetch STOP stage=$stage line=$($_.InvocationInfo.ScriptLineNumber) type=$($_.Exception.GetType().Name)."
 throw 'Pinned runtime prefetch stopped; sensitive error details suppressed.'
}finally{
 if($api){$api.DefaultRequestHeaders.Authorization=$null;$api.Dispose()}
 if($download){$download.Dispose()}
 [Environment]::SetEnvironmentVariable('CI_RUNTIME_TOKEN',$null,'Process')
}
