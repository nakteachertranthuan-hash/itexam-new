# Read-only, exact pinned G1+ runtime and static SQL materializer. No SQL or runtime execution.
# Actual reviewed lock file is intentionally not committed until integrated CI artifact approval.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ApprovedLockSha256)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'G1RouteLabPins.ps1')
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
try{$lock=Read-ITExamG1ApprovedLock $repo $ApprovedLockSha256}
catch{[Environment]::SetEnvironmentVariable('CI_G1_ARTIFACT_TOKEN',$null,'Process');throw 'Reviewed G1 lock absent or refused.'}
$stage='source pin';$api=$null;$publicDownload=$null;$root=$null;$createdRoot=$false;$script:supplementReason='none'
function Read-ITExamG1Bounded([IO.Stream]$stream,[long]$limit){
 Assert-ITExamG1Condition ($limit -gt 0 -and $limit -le 104857600) 'Bounded artifact read cap invalid.'
 $memory=New-Object IO.MemoryStream
 try{
  $buffer=New-Object byte[] 65536
  while(($n=$stream.Read($buffer,0,$buffer.Length)) -gt 0){
   Assert-ITExamG1Condition ($memory.Length+$n -le $limit) 'Artifact exceeded exact byte bound.'
   $memory.Write($buffer,0,$n)
  }
  return ,$memory.ToArray()
 }finally{$memory.Dispose()}
}
function Read-ITExamG1ZipEntry($entry,[long]$exactBytes){
 Assert-ITExamG1ZipEntryShape $entry $exactBytes
 $stream=$entry.Open()
 try{return ,([byte[]](Read-ITExamG1Bounded $stream $exactBytes))}finally{$stream.Dispose()}
}
# Read the exact raw Git object via a private binary child pipe. No PowerShell
# text pipeline, Git archive, checkout filter, normalization, or remote fetch.
function Read-ITExamG1RawGitBlob([string]$gitRepo,[string]$blob,[long]$expectedBytes,[string]$expectedSha256){
 $script:supplementReason='blob-identity'
 Assert-ITExamG1Hex $blob 40
 Assert-ITExamG1Hex $expectedSha256 64
 Assert-ITExamG1Condition ($expectedBytes -gt 0 -and $expectedBytes -le 4194304) 'Raw blob byte bound invalid.'
 $script:supplementReason='raw-git-start'
 Assert-ITExamG1Condition ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable('CI_G1_ARTIFACT_TOKEN','Process'))) 'Artifact token must be cleared before raw blob recovery.'
 # Match the fixed Git-for-Windows executable observed in the hosted checkout
 # log. Never coerce an ambiguous Get-Command.Source array to a process path.
 [string]$git='C:\Program Files\Git\bin\git.exe'
 $gitItem=Get-Item -LiteralPath $git -ErrorAction Stop
 Assert-ITExamG1Condition (-not $gitItem.PSIsContainer -and -not ($gitItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $gitItem.FullName -ieq $git -and $gitItem.Length -gt 0) 'Fixed Git-for-Windows executable unavailable.'
 $repoItem=Get-Item -LiteralPath $gitRepo -ErrorAction Stop
 Assert-ITExamG1Condition ($repoItem.PSIsContainer -and -not ($repoItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Raw Git working directory refused.'
 $psi=[Diagnostics.ProcessStartInfo]::new()
 $psi.FileName=$git;$psi.WorkingDirectory=$repoItem.FullName;$psi.Arguments=('cat-file blob '+$blob)
 Assert-ITExamG1Condition ($psi.FileName -ceq $git -and [IO.Directory]::Exists($psi.WorkingDirectory)) 'Fixed Git scalar launcher preflight refused.'
 $psi.UseShellExecute=$false;$psi.CreateNoWindow=$true
 $psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 $process=$null;$memory=New-Object IO.MemoryStream
 try{
  $process=[Diagnostics.Process]::Start($psi)
  Assert-ITExamG1Condition ($null -ne $process) 'Private raw Git child unavailable.'
  # Git error text is never displayed. Bound the child lifetime and raw bytes.
  $stderr=$process.StandardError.ReadToEndAsync()
  $stream=$process.StandardOutput.BaseStream;$buffer=New-Object byte[] 65536
  $deadline=[DateTime]::UtcNow.AddSeconds(15)
  while($true){
   $script:supplementReason='raw-stream-read'
   $remaining=[int][Math]::Max(1.0,($deadline-[DateTime]::UtcNow).TotalMilliseconds)
   Assert-ITExamG1Condition ([DateTime]::UtcNow -lt $deadline) 'Raw Git read timed out.'
   $task=$stream.ReadAsync($buffer,0,$buffer.Length)
   Assert-ITExamG1Condition ($task.Wait($remaining)) 'Raw Git stream timed out.'
   $n=$task.Result;if($n -eq 0){break}
   $script:supplementReason='raw-byte-limit'
   Assert-ITExamG1Condition ($memory.Length+$n -le $expectedBytes) 'Raw Git output exceeded exact byte pin.'
   $memory.Write($buffer,0,$n)
  }
  $script:supplementReason='raw-exit'
  $remaining=[int][Math]::Max(1.0,($deadline-[DateTime]::UtcNow).TotalMilliseconds)
  Assert-ITExamG1Condition ($process.WaitForExit($remaining) -and $process.ExitCode -eq 0 -and $stderr.Wait($remaining)) 'Raw Git child failed or timed out.'
  [byte[]]$bytes=$memory.ToArray()
  $script:supplementReason='raw-length'
  Assert-ITExamG1Condition ($bytes.Length -eq $expectedBytes) 'Raw Git byte count mismatch.'
  $script:supplementReason='raw-sha256'
  Assert-ITExamG1Condition ((Get-ITExamG1Sha256 $bytes) -ceq $expectedSha256) 'Raw Git SHA256 mismatch.'
  $script:supplementReason='raw-git-sha1'
  [byte[]]$header=[Text.Encoding]::ASCII.GetBytes(('blob '+$bytes.Length.ToString([Globalization.CultureInfo]::InvariantCulture)+[char]0))
  $object=New-Object byte[] ($header.Length+$bytes.Length)
  [Array]::Copy($header,0,$object,0,$header.Length);[Array]::Copy($bytes,0,$object,$header.Length,$bytes.Length)
  $sha1=[Security.Cryptography.SHA1]::Create()
  try{$actualBlob=[BitConverter]::ToString($sha1.ComputeHash($object)).Replace('-','').ToLowerInvariant()}finally{$sha1.Dispose()}
  Assert-ITExamG1Condition ($actualBlob -ceq $blob) 'Raw Git blob object hash mismatch.'
  $script:supplementReason='none'
  return ,$bytes
 }finally{
  $memory.Dispose()
  if($process){
   # Only this exact private cat-file child handle, never any IIS/SQL worker PID.
   if(-not $process.HasExited){$process.Kill();[void]$process.WaitForExit(5000)}
   $process.Dispose()
  }
 }
}
function Text-ITExamG1Bytes([byte[]]$bytes){return [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)}
function Get-ITExamG1ApiJson([string]$uri){
 $response=$api.GetAsync($uri).GetAwaiter().GetResult()
 try{
  Assert-ITExamG1Condition ([int]$response.StatusCode -eq 200) 'GitHub pinned metadata read failed.'
  $stream=$response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
  try{[byte[]]$bytes=Read-ITExamG1Bounded $stream 1048576}finally{$stream.Dispose()}
  return ((Text-ITExamG1Bytes $bytes)|ConvertFrom-Json)
 }finally{$response.Dispose()}
}
function Get-ITExamG1Archive($pin){
 # Only the fixed repository and exact artifact ID from the approved lock.
 $uri='https://api.github.com/repos/nakteachertranthuan-hash/itexam-new/actions/artifacts/'+[long]$pin.id
 $meta=Get-ITExamG1ApiJson $uri
 Assert-ITExamG1Condition ([long]$meta.id -eq [long]$pin.id -and $meta.name -ceq $pin.name -and
    [long]$meta.size_in_bytes -eq [long]$pin.zip_bytes -and -not $meta.expired -and
    $meta.digest -ceq ('sha256:'+ $pin.zip_sha256) -and
    [long]$meta.workflow_run.id -eq [long]$lock.candidate.run_id -and
    $meta.workflow_run.head_sha -ceq $lock.candidate.source_commit -and
    $meta.workflow_run.head_branch -ceq $lock.candidate.head_branch -and
    [long]$meta.workflow_run.repository_id -eq 1471092931 -and [long]$meta.workflow_run.head_repository_id -eq 1471092931) 'Pinned artifact metadata mismatch.'
 $redirect=$api.GetAsync($uri+'/zip',[System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
 try{
  Assert-ITExamG1Condition ([int]$redirect.StatusCode -eq 302 -and $redirect.Headers.Location) 'Expected single signed GitHub artifact redirect.'
  $location=$redirect.Headers.Location
  Assert-ITExamG1Condition ($location.IsAbsoluteUri -and $location.Scheme -ceq 'https' -and $location.Port -eq 443 -and
     $location.UserInfo.Length -eq 0 -and ($location.Host.EndsWith('.blob.core.windows.net',[StringComparison]::OrdinalIgnoreCase) -or
     $location.Host.EndsWith('.actions.githubusercontent.com',[StringComparison]::OrdinalIgnoreCase) -or
     $location.Host.EndsWith('.githubusercontent.com',[StringComparison]::OrdinalIgnoreCase))) 'Signed storage redirect host refused.'
 }finally{$redirect.Dispose()}
 # Independent anonymous client; no GitHub Authorization header reaches signed storage.
 Assert-ITExamG1Condition ($null -eq $publicDownload.DefaultRequestHeaders.Authorization) 'Signed download authentication refused.'
 $download=$publicDownload.GetAsync($location,[System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
 try{
  Assert-ITExamG1Condition ([int]$download.StatusCode -eq 200) 'Signed artifact download failed.'
  $stream=$download.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
  try{[byte[]]$bytes=Read-ITExamG1Bounded $stream ([long]$pin.zip_bytes)}finally{$stream.Dispose()}
 }finally{$download.Dispose();$location=$null}
 Assert-ITExamG1Condition ($bytes.Length -eq [long]$pin.zip_bytes -and (Get-ITExamG1Sha256 $bytes) -ceq $pin.zip_sha256) 'Exact ZIP SHA256/size mismatch.'
 return ,$bytes
}
function Assert-ITExamG1ManifestIdentity($manifest){
 Assert-ITExamG1Condition ($manifest.source_commit -ceq $lock.candidate.source_commit -and
    $manifest.source_tree_verified_baseline -ceq $lock.candidate.source_commit -and
    [string]$manifest.run_id -ceq [string]$lock.candidate.run_id -and
    [string]$manifest.run_attempt -ceq [string]$lock.candidate.run_attempt) 'Exact artifact manifest provenance mismatch.'
}
function Verify-ITExamG1Archive($zip,$pin,$isRuntime){
 $names=@($zip.Entries|ForEach-Object{$_.FullName})
 Assert-ITExamG1UniquePaths $names
 [byte[]]$manifestBytes=Read-ITExamG1ZipEntry ($zip.GetEntry('manifest.json')) ([long]$pin.manifest_bytes)
 Assert-ITExamG1Condition ((Get-ITExamG1Sha256 $manifestBytes) -ceq $pin.manifest_sha256) 'Pinned manifest SHA mismatch.'
 $manifest=(Text-ITExamG1Bytes $manifestBytes)|ConvertFrom-Json
 Assert-ITExamG1ManifestIdentity $manifest
 $records=@($manifest.files)
 $paths=@($records|ForEach-Object{[string]$_.path})
 Assert-ITExamG1Condition ($records.Count -eq ($names.Count-1) -and @($paths|Sort-Object -Unique).Count -eq $records.Count -and
    @($names|Where-Object{$_ -cnotin ($paths+@('manifest.json'))}).Count -eq 0 -and
    @($paths|Where-Object{$_ -cnotin $names}).Count -eq 0) 'Exact manifest/archive set mismatch.'
 if($isRuntime){
  $overlays=@($records|Where-Object{$_.path -clike 'site-overlay/*'})
  $review=@($records|Where-Object{$_.path -clike 'review-only/*'})
  Assert-ITExamG1Condition ($records.Count -eq [int]$pin.files_count -and $overlays.Count -eq [int]$pin.overlay_count -and
     $manifest.overlay_file_count -eq [int]$pin.overlay_count -and $review.Count -eq @($pin.review_paths).Count -and
     @($review|Where-Object{$_.path -cnotin @($pin.review_paths)}).Count -eq 0) 'Exact runtime/review count mismatch.'
  $dll=@($overlays|Where-Object{$_.path -ceq 'site-overlay/bin/itexam-v2.dll'})
  Assert-ITExamG1Condition ($dll.Count -eq 1 -and [long]$dll[0].bytes -eq [long]$pin.dll_bytes -and $dll[0].sha256 -ceq $pin.dll_sha256) 'Exact candidate DLL record mismatch.'
 }else{
  Assert-ITExamG1Condition ($records.Count -eq 2 -and @($paths|Where-Object{$_ -cnotin @('full-schema-REVIEW-ONLY.sql','migration-ids.txt')}).Count -eq 0 -and
     $manifest.source_dll_sha256 -ceq $lock.runtime.dll_sha256 -and $manifest.generator_sha256 -ceq $pin.generator_sha256 -and $manifest.generator_blob_sha -ceq $pin.generator_blob_sha) 'Static SQL must come from same exact candidate DLL, text only.'
  Assert-ITExamG1SameIds $manifest.migration_ids $pin.migration_ids
 }
 $total=0L;$sql=$null;$ids=$null
 foreach($record in $records){
  $path=[string]$record.path
  Assert-ITExamG1ArchivePath $path
  Assert-ITExamG1Hex ([string]$record.sha256) 64
  Assert-ITExamG1Condition ([long]$record.bytes -gt 0 -and [long]$record.bytes -le 16777216) 'Entry byte bound invalid.'
  if($isRuntime -and $path -clike 'site-overlay/*'){Assert-ITExamG1OverlayPath $path}
  [byte[]]$bytes=Read-ITExamG1ZipEntry ($zip.GetEntry($path)) ([long]$record.bytes)
  Assert-ITExamG1Condition ($bytes.Length -eq $record.bytes -and (Get-ITExamG1Sha256 $bytes) -ceq $record.sha256) 'Per-entry SHA256 or byte count mismatch.'
  $total+=$bytes.Length
  Assert-ITExamG1Condition ($total -le 209715200) 'Verified uncompressed byte bound exceeded.'
  if(-not $isRuntime -and $path -ceq 'full-schema-REVIEW-ONLY.sql'){$sql=$bytes}
  if(-not $isRuntime -and $path -ceq 'migration-ids.txt'){$ids=$bytes}
 }
 if($isRuntime){Assert-ITExamG1Condition ($total -eq [long]$pin.total_bytes) 'Pinned total runtime bytes mismatch.'}
 else{
  Assert-ITExamG1Condition ($sql -and $ids -and $sql.Length -eq [long]$pin.sql_bytes -and $ids.Length -eq [long]$pin.ids_bytes -and
    (Get-ITExamG1Sha256 $sql) -ceq $pin.sql_sha256 -and (Get-ITExamG1Sha256 $ids) -ceq $pin.ids_sha256) 'Static SQL/IDs exact byte pin mismatch.'
  $idList=@((Text-ITExamG1Bytes $ids)-split '\r?\n'|Where-Object{$_})
  Assert-ITExamG1SameIds $idList $pin.migration_ids
  Assert-ITExamG1SqlSafety (Text-ITExamG1Bytes $sql) $idList
 }
 return [pscustomobject]@{Records=$records;ManifestBytes=$manifestBytes;Sql=$sql;Ids=$ids}
}
try{
 $origin=(& git -C $repo remote get-url origin).Trim()
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and $origin -cmatch '^https://github\.com/nakteachertranthuan-hash/itexam-new(?:\.git)?$') 'Repository origin mismatch.'
 $source=[string]$lock.candidate.source_commit
 & git -C $repo fetch --no-tags --depth=1 origin $source
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and (& git -C $repo rev-parse FETCH_HEAD).Trim() -ceq $source) 'Exact candidate source fetch failed.'
 $tree=(& git -C $repo rev-parse ($source+'^{tree}')).Trim()
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and $tree -ceq $lock.candidate.source_tree) 'Exact candidate tree mismatch.'
 $paths=@(& git -C $repo ls-tree -r --name-only $source -- Migrations)
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0) 'Candidate migration source inventory failed.'
 $idsFromTree=@($paths|ForEach-Object{if($_ -cmatch '^Migrations/([0-9]{15}_[A-Za-z0-9_]+)\.Designer\.cs$'){$Matches[1]}}|Sort-Object)
 Assert-ITExamG1SameIds $idsFromTree $lock.schema.migration_ids
 $generatorBlob=(& git -C $repo rev-parse ($source+':tools/G1RouteSchemaScripts.cs')).Trim()
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and $generatorBlob -ceq $lock.schema.generator_blob_sha) 'Reviewed generator source blob mismatch.'
 foreach($record in @($lock.supplements)){
  $blob=(& git -C $repo rev-parse ($source+':'+[string]$record.path)).Trim()
  Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and $blob -ceq $record.git_blob_sha) 'Exact supplementary source object mismatch.'
 }
 Write-Host 'PASS exact reviewed source tree, migration IDs and config/static blobs. Checkout runtime never used.'
 $stage='successful candidate CI and exact artifacts'
 Assert-ITExamG1Condition (-not [string]::IsNullOrWhiteSpace($env:CI_G1_ARTIFACT_TOKEN)) 'Read-only artifact token unavailable.'
 Add-Type -AssemblyName System.Net.Http
 Add-Type -AssemblyName System.IO.Compression
 $handler=[Net.Http.HttpClientHandler]::new();$handler.AllowAutoRedirect=$false
 $api=[Net.Http.HttpClient]::new($handler);$api.Timeout=[TimeSpan]::FromSeconds(60)
 $api.DefaultRequestHeaders.UserAgent.ParseAdd('ITExam-G1-exact-pinned-artifact')
 $api.DefaultRequestHeaders.Accept.ParseAdd('application/vnd.github+json')
 [void]$api.DefaultRequestHeaders.TryAddWithoutValidation('X-GitHub-Api-Version','2022-11-28')
 $api.DefaultRequestHeaders.Authorization=[Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$env:CI_G1_ARTIFACT_TOKEN)
 $downloadHandler=[Net.Http.HttpClientHandler]::new();$downloadHandler.AllowAutoRedirect=$false
 $publicDownload=[Net.Http.HttpClient]::new($downloadHandler);$publicDownload.Timeout=[TimeSpan]::FromSeconds(90)
 $run=Get-ITExamG1ApiJson ('https://api.github.com/repos/nakteachertranthuan-hash/itexam-new/actions/runs/'+[long]$lock.candidate.run_id)
 Assert-ITExamG1Condition ([long]$run.id -eq [long]$lock.candidate.run_id -and [long]$run.run_attempt -eq [long]$lock.candidate.run_attempt -and
    $run.status -ceq 'completed' -and $run.conclusion -ceq 'success' -and $run.head_sha -ceq $source -and
    $run.head_branch -ceq $lock.candidate.head_branch -and [long]$run.repository.id -eq 1471092931 -and
    [long]$run.head_repository.id -eq 1471092931) 'Integrated build/test run is not the exact pinned successful run.'
 [byte[]]$nunitArchive=Get-ITExamG1Archive $lock.candidate.nunit
 [byte[]]$runtimeArchive=Get-ITExamG1Archive $lock.runtime
 [byte[]]$schemaArchive=Get-ITExamG1Archive $lock.schema
 $api.DefaultRequestHeaders.Authorization=$null;$api.Dispose();$api=$null
 $publicDownload.Dispose();$publicDownload=$null
 [Environment]::SetEnvironmentVariable('CI_G1_ARTIFACT_TOKEN',$null,'Process')
 $stage='verify exact NUnit artifact and all mandatory route cases'
 $testMemory=[IO.MemoryStream]::new($nunitArchive,$false)
 $testZip=[IO.Compression.ZipArchive]::new($testMemory,[IO.Compression.ZipArchiveMode]::Read,$false)
 try{
  Assert-ITExamG1Condition ($testZip.Entries.Count -eq 1 -and $testZip.Entries[0].FullName -ceq 'TestResult.xml') 'Unexpected NUnit artifact set.'
  [byte[]]$xmlBytes=Read-ITExamG1ZipEntry ($testZip.GetEntry('TestResult.xml')) ([long]$lock.candidate.nunit.xml_bytes)
  Assert-ITExamG1Condition ((Get-ITExamG1Sha256 $xmlBytes) -ceq $lock.candidate.nunit.xml_sha256) 'Pinned NUnit XML mismatch.'
  $xmlMemory=[IO.MemoryStream]::new($xmlBytes,$false)
  $xmlSettings=[Xml.XmlReaderSettings]::new();$xmlSettings.DtdProcessing=[Xml.DtdProcessing]::Prohibit;$xmlSettings.XmlResolver=$null
  $reader=[Xml.XmlReader]::Create($xmlMemory,$xmlSettings)
  try{$xml=[Xml.XmlDocument]::new();$xml.XmlResolver=$null;$xml.Load($reader)}finally{$reader.Dispose();$xmlMemory.Dispose()}
  $result=$xml.SelectSingleNode('/test-run')
  Assert-ITExamG1Condition ($result -and $result.result -ceq 'Passed' -and [long]$result.total -eq [long]$lock.candidate.test_count -and
     [long]$result.passed -eq [long]$lock.candidate.test_passed -and [long]$result.failed -eq 0 -and
     [long]$result.skipped -eq 0 -and [long]$result.inconclusive -eq 0 -and [long]$result.warnings -eq 0) 'Exact integrated NUnit totals are not entirely green.'
  foreach($name in @('StateChangingNavigationActionsRequirePostRoleAndCsrf','RoomCodeFailuresAreScopedToStudentAndExamAndExpire','LessonReadDoesNotRecordVisitButExplicitStudyDoes','ConcurrentStartsResumeOneAttemptOnSeparateSqlConnections')){
   $case=$xml.SelectSingleNode("//test-case[@name='$name']")
   Assert-ITExamG1Condition ($case -and $case.result -ceq 'Passed') 'Mandatory route case missing/failing in candidate CI.'
  }
  $workspace=@($xml.SelectNodes("//test-case[starts-with(@name,'WorkspaceReadDoesNotCreateReopenOrChangeQueue(')]"))
  Assert-ITExamG1Condition ($workspace.Count -eq 2 -and @($workspace|Where-Object{$_.result -cne 'Passed'}).Count -eq 0) 'Mandatory workspace SQL cases missing/failing.'
 }finally{$testZip.Dispose();$testMemory.Dispose();$nunitArchive=$null}
 Write-Host ('PASS exact integrated NUnit artifact '+$lock.candidate.test_count+'/'+$lock.candidate.test_count+' and mandatory route cases.')
 $stage='verify both ZIP manifests and all files before writing'
 $runtimeMemory=[IO.MemoryStream]::new($runtimeArchive,$false)
 $runtimeZip=[IO.Compression.ZipArchive]::new($runtimeMemory,[IO.Compression.ZipArchiveMode]::Read,$false)
 $schemaMemory=[IO.MemoryStream]::new($schemaArchive,$false)
 $schemaZip=[IO.Compression.ZipArchive]::new($schemaMemory,[IO.Compression.ZipArchiveMode]::Read,$false)
 try{
  $runtime=Verify-ITExamG1Archive $runtimeZip $lock.runtime $true
  $schema=Verify-ITExamG1Archive $schemaZip $lock.schema $false
  Write-Host 'PASS both pinned ZIP/manifest digests, exact file sets, all per-file hashes, same-candidate DLL and reviewed static migration SQL/IDs.'
  $stage='materialize verified non-executable static schema and runtime overlay'
  $root=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-g1-route-pinned'
  Assert-ITExamG1Condition (-not (Test-Path -LiteralPath $root)) 'Pinned materialization destination must be fresh.'
  New-Item -ItemType Directory -Path $root|Out-Null;$createdRoot=$true
  $runtimeRoot=Join-Path $root 'runtime';$schemaRoot=Join-Path $root 'schema';$suppRoot=Join-Path $root 'supplements'
  New-Item -ItemType Directory -Path $runtimeRoot,$schemaRoot,$suppRoot|Out-Null
  $prefix=[IO.Path]::GetFullPath($runtimeRoot).TrimEnd('\')+'\'
  foreach($record in @($runtime.Records|Where-Object{$_.path -clike 'site-overlay/*'})){
   $file=[IO.Path]::GetFullPath((Join-Path $runtimeRoot ([string]$record.path).Replace('/','\')))
   Assert-ITExamG1Condition ($file.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -and -not (Test-Path -LiteralPath $file)) 'Overlay extraction path refused.'
   New-Item -ItemType Directory -Path (Split-Path $file -Parent) -Force|Out-Null
   [byte[]]$bytes=Read-ITExamG1ZipEntry ($runtimeZip.GetEntry([string]$record.path)) ([long]$record.bytes)
   Assert-ITExamG1Condition ((Get-ITExamG1Sha256 $bytes) -ceq $record.sha256) 'Overlay extraction SHA mismatch.'
   [IO.File]::WriteAllBytes($file,$bytes)
  }
  [IO.File]::WriteAllBytes((Join-Path $runtimeRoot 'manifest.json'),$runtime.ManifestBytes)
  [IO.File]::WriteAllBytes((Join-Path $schemaRoot 'full-schema-REVIEW-ONLY.sql'),$schema.Sql)
  [IO.File]::WriteAllBytes((Join-Path $schemaRoot 'migration-ids.txt'),$schema.Ids)
  [IO.File]::WriteAllBytes((Join-Path $schemaRoot 'manifest.json'),$schema.ManifestBytes)
 }finally{
  $runtimeZip.Dispose();$runtimeMemory.Dispose();$schemaZip.Dispose();$schemaMemory.Dispose()
  $runtimeArchive=$null;$schemaArchive=$null
 }
 $stage='supplement exact three-path whitelist'
 $script:supplementReason='supplement-whitelist'
 $labels=[ordered]@{'Web.config'='root-web-config';'Views/Web.config'='views-web-config';'Resources/logo.png'='static-logo'}
 Assert-ITExamG1Condition (@($lock.supplements).Count -eq 3 -and @($lock.supplements.path|Sort-Object -Unique).Count -eq 3 -and @($lock.supplements.path|Where-Object{$_ -cnotin @($labels.Keys)}).Count -eq 0) 'Supplementary raw path whitelist mismatch.'
 $suppPrefix=[IO.Path]::GetFullPath($suppRoot).TrimEnd('\')+'\'
 foreach($entry in @($lock.supplements)){
  $path=[string]$entry.path
  $stage='supplement '+$labels[$path]
  $script:supplementReason='source-blob-pin'
  $sourceBlob=(& git -C $repo rev-parse ($source+':'+$path)).Trim()
  Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and $sourceBlob -ceq $entry.git_blob_sha) 'Exact source commit/path blob mismatch.'
  [byte[]]$bytes=Read-ITExamG1RawGitBlob $repo $sourceBlob ([long]$entry.bytes) ([string]$entry.sha256)
  $script:supplementReason='target-boundary'
  $target=[IO.Path]::GetFullPath((Join-Path $suppRoot ($path.Replace('/','\'))))
  Assert-ITExamG1Condition ($target.StartsWith($suppPrefix,[StringComparison]::OrdinalIgnoreCase) -and -not (Test-Path -LiteralPath $target)) 'Supplement target path refused.'
  $parent=Split-Path $target -Parent
  New-Item -ItemType Directory -Path $parent -Force|Out-Null
  Assert-ITExamG1Condition (-not ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Supplement parent link refused.'
  $script:supplementReason='target-write'
  [IO.File]::WriteAllBytes($target,$bytes)
  $script:supplementReason='target-verify'
  Assert-ITExamG1Condition ((Get-Item -LiteralPath $target).Length -eq [long]$entry.bytes -and (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $entry.sha256) 'Supplement write verification mismatch.'
  $script:supplementReason='none'
  Write-Host ('PASS exact raw supplement '+$labels[$path]+' (Git blob, length and SHA256).')
 }
 [ordered]@{approved_lock_sha256=$ApprovedLockSha256;source_commit=$source;source_tree=$tree;run_id=$lock.candidate.run_id;
  runtime_zip_sha256=$lock.runtime.zip_sha256;dll_sha256=$lock.runtime.dll_sha256;sql_sha256=$lock.schema.sql_sha256;
  migration_count=@($lock.schema.migration_ids).Count;verified=$true;executed_runtime=$false;executed_sql=$false
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $root 'verified.json') -Encoding UTF8
 Write-Host 'PASS exact candidate and static SQL materialized; review-only files/executables not extracted, no SQL/runtime execution.'
}
catch{
 $safeReasons=@('none','blob-identity','raw-git-start','raw-stream-read','raw-byte-limit','raw-exit','raw-length','raw-sha256','raw-git-sha1','supplement-whitelist','source-blob-pin','target-boundary','target-write','target-verify')
 $reason=if($script:supplementReason -cin $safeReasons){$script:supplementReason}else{'none'}
 Write-Host ('G1 pin materialization STOP stage='+$stage+' reason='+$reason+' type='+$_.Exception.GetType().Name)
 if($createdRoot -and $root -and (Test-Path -LiteralPath $root)){Remove-Item -LiteralPath $root -Recurse -Force}
 throw 'Pinned G1 materialization stopped; sensitive details suppressed.'
}finally{
 if($api){$api.DefaultRequestHeaders.Authorization=$null;$api.Dispose()}
 if($publicDownload){$publicDownload.Dispose()}
 [Environment]::SetEnvironmentVariable('CI_G1_ARTIFACT_TOKEN',$null,'Process')
}
