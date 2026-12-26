# Optional child gate of a future G1+ GitHub-hosted full IIS lab. It cannot provision,
# deploy, connect to hosting, or run against the old Phase1 schema. Caller owns outer
# lab teardown, the pinned manifest/materializer, and post-positive ACK reconciliation.
[CmdletBinding()]
param(
 [Parameter(Mandatory=$true)][string]$ApprovedRef,
 [Parameter(Mandatory=$true)][string]$ApprovedHarnessSha,
 [Parameter(Mandatory=$true)][string]$ApprovedRuntimeSha,
 [Parameter(Mandatory=$true)][string]$ApprovedManifestSha256,
 [Parameter(Mandatory=$true)][string]$ApprovedDllSha256,
 [Parameter(Mandatory=$true)][string]$ApprovedK6Sha256,
 [Parameter(Mandatory=$true)][string]$ManifestPath,
 [Parameter(Mandatory=$true)][string]$K6Path,
 [Parameter(Mandatory=$true)][int]$MigrationCount,
 [Parameter(Mandatory=$true)][string]$Prefix,
 [Parameter(Mandatory=$true)][int]$ExamId,
 [Parameter(Mandatory=$true)][int]$TopicId,
 [int]$LessonId=0
)
$ErrorActionPreference='Stop'
function Need($condition,[string]$message){if(-not $condition){throw $message}}
Need ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and
      $env:LAB_RUNNER_ENV -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows' -and
      $env:GITHUB_REPOSITORY -ceq 'nakteachertranthuan-hash/itexam-new' -and $env:GITHUB_EVENT_NAME -ceq 'push') 'Only disposable GitHub-hosted Windows lab.'
Need ($ApprovedRef -match '^refs/heads/refactor/technical-audit-g[1-5][a-zA-Z0-9/_-]*$' -and $ApprovedRef -ceq $env:GITHUB_REF) 'Refused unapproved/non-feature ref.'
Need ($ApprovedHarnessSha -cmatch '^[0-9a-f]{40}$' -and $ApprovedHarnessSha -ceq $env:GITHUB_SHA -and
      $ApprovedRuntimeSha -cmatch '^[0-9a-f]{40}$') 'Invalid pinned source SHA.'
foreach($hash in @($ApprovedManifestSha256,$ApprovedDllSha256,$ApprovedK6Sha256)){
 Need ($hash -cmatch '^[0-9a-f]{64}$') 'Invalid pinned digest.'
}
Need ($MigrationCount -eq 47 -and $Prefix -cmatch '^lt_[a-z0-9]{3,12}$' -and $ExamId -gt 0 -and $TopicId -gt 0 -and $LessonId -ge 0) 'Invalid synthetic fixture.'
Need ($env:LOADTEST_PASSWORD.Length -ge 12 -and $env:ITEXAM_ROUTE_CLIENT_SQL_PASSWORD -cmatch '^Qa!9[A-F0-9]{64}$') 'Synthetic fixture/scoped SQL credential unavailable.'
foreach($var in @('HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','K6_HTTP_DEBUG','K6_CLOUD_TOKEN','K6_CLOUD_STACK_ID','GOOGLE_APPLICATION_CREDENTIALS')){
 Need ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($var,'Process'))) 'Unsafe proxy/debug/cloud environment.'
}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$actualHead=(& git -C $repo rev-parse HEAD).Trim()
Need ($LASTEXITCODE -eq 0 -and $actualHead -ceq $ApprovedHarnessSha) 'Harness checkout differs.'
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-iis-load-lab'
$site=(Resolve-Path (Join-Path $lab 'site')).Path
$report=(Resolve-Path (Join-Path $lab 'report')).Path
$manifest=(Resolve-Path -LiteralPath $ManifestPath).Path
$k6=(Resolve-Path -LiteralPath $K6Path).Path
function UnderLab([string]$path){
 return $path.StartsWith($lab.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)
}
Need ((UnderLab $manifest) -and (UnderLab $k6) -and [IO.Path]::GetFileName($k6) -ieq 'k6.exe') 'Manifest/executable outside owned lab.'
function DigestFile([string]$path){return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
Need ((DigestFile $manifest) -ceq $ApprovedManifestSha256 -and (DigestFile $k6) -ceq $ApprovedK6Sha256) 'Artifact or k6 SHA256 mismatch.'
$m=Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
Need ($m.source_commit -ceq $ApprovedRuntimeSha -and $m.source_tree_verified_baseline -ceq $ApprovedRuntimeSha) 'Manifest source mismatch.'
$overlay=@($m.files|Where-Object{$_.path -clike 'site-overlay/*'})
Need ($overlay.Count -gt 0 -and $overlay.Count -eq [int]$m.overlay_file_count) 'Incomplete pinned overlay.'
$seen=@{}
foreach($entry in $overlay){
 $rel=([string]$entry.path).Substring('site-overlay/'.Length)
 Need ($rel -cmatch '^(Views/|Content/|Scripts/|bin/|Global\.asax$|favicon\.ico$)' -and
       $rel -notmatch '(^|/)\.\.(/|$)|[:\\]' -and -not $seen.ContainsKey($rel) -and
       $entry.sha256 -cmatch '^[0-9a-f]{64}$') 'Malformed/duplicate overlay manifest entry.'
 $seen[$rel]=$true
 $file=Join-Path $site ($rel.Replace('/','\'))
 $item=Get-Item -LiteralPath $file
 Need (-not $item.PSIsContainer -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
       $item.Length -eq [long]$entry.bytes -and (DigestFile $file) -ceq [string]$entry.sha256) 'Live site overlay differs from pinned runtime.'
}
Need ($seen.ContainsKey('bin/itexam-v2.dll') -and (DigestFile (Join-Path $site 'bin\itexam-v2.dll')) -ceq $ApprovedDllSha256) 'Wrong live assembly.'
# No external API credentials, and only the known loopback SQL configuration.
[xml]$config=Get-Content -LiteralPath (Join-Path $site 'App_Data\ITExamConfig\connectionStrings.config') -Raw
$connections=@($config.connectionStrings.add|Where-Object{$_.name -eq 'ItExamDbConnection'})
Need ($connections.Count -eq 1) 'Wrong connection configuration.'
$builder=[System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$connections[0].connectionString)
Need ($builder['Data Source'] -ceq 'tcp:127.0.0.1,15433' -and $builder['Initial Catalog'] -ceq 'ITExam_LoadTest_CI' -and
      $builder['Integrated Security'] -eq $false -and $builder['User ID'] -ceq 'ITExamLabWeb' -and $builder['Password'] -cmatch '^Qa!9[A-F0-9]{64}$' -and
      $builder['Encrypt'] -eq $true -and $builder['TrustServerCertificate'] -eq $true -and $builder['Persist Security Info'] -eq $false -and
      -not $builder['AttachDBFilename'] -and -not $builder['Failover Partner']) 'Wrong live database configuration.'
$webPassword=[string]$builder['Password']
$builder['Password']=''
[xml]$settings=Get-Content -LiteralPath (Join-Path $site 'AppSettings.config') -Raw
foreach($key in @('GoogleDrive:ServiceAccountKeyPath','GoogleEmail:ServiceAccountKeyPath')){
 $setting=@($settings.appSettings.add|Where-Object{$_.key -ceq $key})
 Need ($setting.Count -eq 1 -and $setting[0].value -cmatch '^~/App_Data/QA_DISABLED_[A-Z_]+\.json$') 'External integration not disabled.'
 Need (-not (Test-Path -LiteralPath (Join-Path $site ([string]$setting[0].value).Substring(2).Replace('/','\')))) 'Unexpected credential file.'
}
Import-Module WebAdministration
$website=Get-Website -Name 'ITExamLoadLab'
$binding=@(Get-WebBinding -Name 'ITExamLoadLab')
Need ($website.applicationPool -ceq 'ITExamLoadLab' -and
      [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables([string]$website.physicalPath)) -ieq $site -and
      $binding.Count -eq 1 -and $binding[0].protocol -ceq 'https' -and
      $binding[0].bindingInformation -ceq '127.0.0.1:18443:itexam-load.staging.example') 'Wrong live IIS site/binding.'
$resolved=@([Net.Dns]::GetHostAddresses('itexam-load.staging.example'))
Need ($resolved.Count -eq 1 -and $resolved[0].ToString() -ceq '127.0.0.1') 'Non-loopback DNS refused.'
$loop=@(Get-NetIPAddress -AddressFamily IPv4 -IPAddress 127.0.0.1)
Need ($loop.Count -eq 1) 'Loopback NIC ambiguous.'
$external=@(Get-NetIPInterface|Where-Object{$_.InterfaceIndex -ne $loop[0].InterfaceIndex}|Select-Object -ExpandProperty InterfaceAlias -Unique|Sort-Object)
Need ($external.Count -ge 1 -and @(Get-NetFirewallProfile|Where-Object{-not $_.Enabled}).Count -eq 0) 'External firewall inactive.'
$listeners=@(Get-NetTCPConnection -LocalPort 15433 -State Listen)
Need ($listeners.Count -ge 1 -and @($listeners|Where-Object{$_.LocalAddress -cne '127.0.0.1'}).Count -eq 0 -and
      @($listeners.OwningProcess|Sort-Object -Unique).Count -eq 1) 'SQL listener not exclusively owned loopback.'
$programs=@{
 'ITExamLoadLab-IIS'=(Join-Path $env:WINDIR 'System32\inetsrv\w3wp.exe')
 'ITExamLoadLab-k6'=$k6
 'ITExamLoadLab-SQL'=(Get-Process -Id $listeners[0].OwningProcess).Path
}
foreach($name in $programs.Keys){
 $rule=Get-NetFirewallRule -PolicyStore ActiveStore -Name $name
 $interfaces=@(($rule|Get-NetFirewallInterfaceFilter).InterfaceAlias|Sort-Object)
 $remote=@(($rule|Get-NetFirewallAddressFilter).RemoteAddress)
 $program=[Environment]::ExpandEnvironmentVariables([string]($rule|Get-NetFirewallApplicationFilter).Program)
 Need ($rule.Enabled.ToString() -eq 'True' -and $rule.Action.ToString() -eq 'Block' -and
       $rule.Direction.ToString() -eq 'Outbound' -and ($interfaces -join '|') -ceq ($external -join '|') -and
       $remote.Count -eq 1 -and $remote[0] -eq 'Any' -and $program -ieq $programs[$name]) 'Non-loopback network isolation missing.'
}
$clientPassword=$env:ITEXAM_ROUTE_CLIENT_SQL_PASSWORD
$clientBuilder=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
$clientBuilder['Data Source']='tcp:127.0.0.1,15433';$clientBuilder['Initial Catalog']='ITExam_LoadTest_CI'
$clientBuilder['Integrated Security']=$false;$clientBuilder['User ID']='ITExamLabClient';$clientBuilder['Password']=$clientPassword
$clientBuilder['Encrypt']=$true;$clientBuilder['TrustServerCertificate']=$true;$clientBuilder['Persist Security Info']=$false
$clientBuilder['Pooling']=$false;$clientBuilder['Connect Timeout']=8
$connection=[System.Data.SqlClient.SqlConnection]::new($clientBuilder.PSBase.ConnectionString)
$clientBuilder['Password']=''
function Command([string]$sql,[hashtable]$parameters=@{}){
 $cmd=$connection.CreateCommand()
 $cmd.CommandText=$sql
 $cmd.CommandTimeout=30
 foreach($name in $parameters.Keys){[void]$cmd.Parameters.AddWithValue($name,$parameters[$name])}
 return $cmd
}
function Scalar([string]$sql,[hashtable]$parameters=@{}){
 $cmd=Command $sql $parameters
 try{return $cmd.ExecuteScalar()}finally{$cmd.Dispose()}
}
function NonQuery([string]$sql,[hashtable]$parameters=@{}){
 $cmd=Command $sql $parameters
 try{return $cmd.ExecuteNonQuery()}finally{$cmd.Dispose()}
}
function HashText([string]$value){
 $sha=[Security.Cryptography.SHA256]::Create()
 try{return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($value))).Replace('-','').ToLowerInvariant()}
 finally{$sha.Dispose()}
}
$connection.Open()
$private=$null;$probeProcess=$null;$updated=$false;$code=$null;$stage='scope-sql-identity';$script:probeDigestKey='none';$script:probeDigestReason='none';$script:probeDigestCount=-1L;$script:probeDigestJsonRows=-1L;$script:probeDigestKind='none'
$oldEnv=@{}
$envNames=@('TARGET_URL','STAGING_HOSTS','QA_PREFIX','STUDENTS','EXAM_ID','TOPIC_ID','MODE','LOGIN_WINDOW_SECONDS',
 'WORK_SECONDS','SAVE_EVERY_SECONDS','LOADTEST_ROOM_CODE','ROUTE_PROBE_SCOPE_FILE','ROUTE_PROBE_RUNTIME_SHA',
 'ROUTE_PROBE_MANIFEST_SHA256','ROUTE_PROBE_DLL_SHA256','K6_NO_USAGE_REPORT','K6_INSECURE_SKIP_TLS_VERIFY',
 'ROUTE_PROBE_EXAM_PHASE','ROUTE_PROBE_ATTEMPT_ID','ROUTE_PROBE_QA','ROUTE_PROBE_QB','ROUTE_PROBE_QC')
function SetProbeEnv([string]$name,[string]$value){[Environment]::SetEnvironmentVariable($name,$value,'Process')}
# Allowlisted synthetic CAS status/check diagnostics only. Raw stdout/stderr,
# response bodies and ACK payloads are never displayed.
function Read-ITExamG1CasDiagnostics([string]$console,[string]$label,[int]$exitCode,[bool]$summaryPresent){
 $phases=@{'cas-prepare'='prepare';'cas-stale'='stale';'cas-confirm'='confirm';'cas-receipt'='receipt'}
 Need ($label -cin @($phases.Keys)) 'Unexpected CAS diagnostics phase.'
 $steps=@('login-page','login','exam-index','protected-exam-start','exam-read','save','submit-stale','submit-confirm','submit-receipt','logout')
 $checks=@('token page','antiforgery token','JSON transport','JSON envelope','scoped exam attempt and questions','same attempt receipt','verified SQL checkpoint IDs','synthetic student login','private synthetic room','protected POST clean redirect','new zero revisions','A server committed with ACK','B server committed A at newer rev','same exam and three question IDs','server revisions before final submit','stale different-byte batch rejected','synthetic student logout')
 $phase=$phases[$label];$httpEvents=0;$checkEvents=0;$ackEvents=0;$receiptEvents=0;$statuses=[ordered]@{};$failed=@();$lastCheck='none'
 if(-not (Test-Path -LiteralPath $console -PathType Leaf)){
  Write-Host ('CAS phase='+$phase+' exit='+$exitCode+' summaryPresent='+$summaryPresent+' consolePresent=false')
  return $false
 }
 try{
  $item=Get-Item -LiteralPath $console -ErrorAction Stop
  Need (-not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $item.Length -le 65536) 'CAS diagnostic console shape refused.'
  $lines=[IO.File]::ReadAllLines($item.FullName,[Text.Encoding]::UTF8)
  Need ($lines.Count -le 128) 'CAS diagnostic line bound exceeded.'
  foreach($line in $lines){
   if([string]::IsNullOrWhiteSpace($line)){continue}
   $isAck=$line.StartsWith('ITEXAM_ACK ',[StringComparison]::Ordinal)
   $isReceipt=$line.StartsWith('ITEXAM_RECEIPT ',[StringComparison]::Ordinal)
   if($isAck -or $isReceipt){
    $evidencePrefix=if($isAck){'ITEXAM_ACK '}else{'ITEXAM_RECEIPT '}
    $record=$line.Substring($evidencePrefix.Length)|ConvertFrom-Json
    $evidenceKeys=if($isAck){@('prefix','username','examId','attemptId','questionId','revision','selectedId')}else{@('prefix','username','examId','attemptId')}
    Need ($null -ne $record -and @($record.PSObject.Properties.Name).Count -eq $evidenceKeys.Count -and
      @($record.PSObject.Properties.Name|Where-Object{$_ -cnotin $evidenceKeys}).Count -eq 0 -and
      $record.prefix -cmatch '^lt_[a-z0-9]{3,12}$' -and $record.username -ceq ($record.prefix+'_s001') -and
      ($record.examId -is [int] -or $record.examId -is [long]) -and $record.examId -gt 0 -and
      $record.attemptId -is [string] -and $record.attemptId -cmatch '^[1-9][0-9]{0,9}$') 'CAS synthetic evidence shape refused.'
    if($isAck){
     Need ($phase -cin @('prepare','confirm') -and $record.questionId -is [string] -and $record.questionId -cmatch '^[1-9][0-9]{0,9}$' -and
       $record.revision -is [string] -and $record.revision -cmatch '^[1-9][0-9]{0,18}$' -and $record.selectedId -cin @('A','B')) 'CAS synthetic ACK shape refused.'
     $ackEvents++
    }else{Need ($phase -ceq 'confirm') 'CAS receipt phase refused.';$receiptEvents++}
    continue
   }
   $isStep=$line.StartsWith('ITEXAM_CAS_STEP ',[StringComparison]::Ordinal)
   $isCheck=$line.StartsWith('ITEXAM_CAS_CHECK ',[StringComparison]::Ordinal)
   Need ($isStep -or $isCheck) 'Unrecognized CAS diagnostic marker.'
   $prefix=if($isStep){'ITEXAM_CAS_STEP '}else{'ITEXAM_CAS_CHECK '}
   $record=$line.Substring($prefix.Length)|ConvertFrom-Json
   $keys=if($isStep){@('phase','step','status')}else{@('phase','check','passed')}
   Need ($null -ne $record -and @($record.PSObject.Properties.Name).Count -eq $keys.Count -and @($record.PSObject.Properties.Name|Where-Object{$_ -cnotin $keys}).Count -eq 0 -and $record.phase -ceq $phase) 'CAS diagnostic record shape refused.'
   if($isStep){
    Need ($record.step -cin $steps -and ($record.status -is [int] -or $record.status -is [long]) -and $record.status -ge 0 -and $record.status -le 599) 'CAS diagnostic HTTP status refused.'
    $httpEvents++;$statuses[[string]$record.step]=[int]$record.status
   }else{
    Need ($record.check -cin $checks -and $record.passed -is [bool]) 'CAS diagnostic check refused.'
    $checkEvents++;$lastCheck=[string]$record.check
    if(-not $record.passed -and $record.check -cnotin $failed){$failed+=@([string]$record.check)}
   }
  }
  $pairs=@($statuses.Keys|ForEach-Object{$_+'='+$statuses[$_]})
  Write-Host ('CAS phase='+$phase+' exit='+$exitCode+' summaryPresent='+$summaryPresent+' httpEvents='+$httpEvents+' checkEvents='+$checkEvents+' ackEvents='+$ackEvents+' receiptEvents='+$receiptEvents+' statuses='+($pairs -join ',')+' lastCheck='+$lastCheck+' failedChecks='+($failed -join '|'))
  return ($httpEvents -gt 0 -and $checkEvents -gt 0 -and $failed.Count -eq 0)
 }catch{
  Write-Warning ('CAS diagnostic refused phase='+$phase+' exit='+$exitCode+' summaryPresent='+$summaryPresent+'; no raw content reported.')
  return $false
 }
}
# Classify only bounded private stderr shape. Never emit raw message, stack,
# code, URL, path, token, credentials or derived string; unknown stays unknown.
function Get-ITExamG1K6ExitCategory([int]$exitCode,[bool]$summaryPresent,[string]$stderrText){
 if($exitCode -eq 0 -and $summaryPresent){return 'success'}
 if([string]::IsNullOrWhiteSpace($stderrText)){return 'empty-stderr'}
 if($stderrText.Length -gt 65536){return 'oversized-stderr'}
 if($stderrText -cmatch '(?m)^panic:'){return 'go-panic'}
 if($stderrText -cmatch '(?m)^fatal error:'){return 'go-fatal'}
 if($stderrText -cmatch '(?m)^(?:GoError|TypeError|ReferenceError|SyntaxError):'){return 'script-error'}
 return 'unclassified-stderr'
}
function RunProbe([string]$script,[string]$label){
 $console=Join-Path $private ($label+'-console.log')
 $summary=Join-Path $private ($label+'-summary.json')
 $values=@('run','--log-format=raw','--console-output',$console,'--summary-export',$summary,$script)
 Need (@($values|Where-Object{$_ -match '["\r\n]'}).Count -eq 0) 'Unsafe child argument.'
 $psi=[Diagnostics.ProcessStartInfo]::new()
 $psi.FileName=$k6;$psi.Arguments=($values|ForEach-Object{'"'+$_+'"'}) -join ' '
 $psi.WorkingDirectory=$repo;$psi.UseShellExecute=$false;$psi.CreateNoWindow=$true
 $psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 # k6 never receives either scoped SQL password, artifact token, GITHUB_ENV or cloud/proxy values.
 $psi.EnvironmentVariables.Clear()
 foreach($key in (@('SystemRoot','WINDIR','ComSpec','TEMP','TMP','USERPROFILE','APPDATA','LOCALAPPDATA','SystemDrive',
    'GITHUB_ACTIONS','RUNNER_ENVIRONMENT','LAB_RUNNER_ENV','GITHUB_SHA','LOADTEST_PASSWORD')+$envNames)){
  $value=[Environment]::GetEnvironmentVariable($key,'Process');if($null -ne $value){$psi.EnvironmentVariables[$key]=$value}
 }
 foreach($key in @('ITEXAM_ROUTE_CLIENT_SQL_PASSWORD','ITEXAM_CI_SQL_PASSWORD','CI_G1_ARTIFACT_TOKEN','GITHUB_TOKEN','GITHUB_ENV','HTTP_PROXY','HTTPS_PROXY','GOOGLE_APPLICATION_CREDENTIALS')){
  Need (-not $psi.EnvironmentVariables.ContainsKey($key)) 'Forbidden child environment.'
 }
 try{
  $script:probeProcess=[Diagnostics.Process]::Start($psi)
  Need ($null -ne $script:probeProcess) 'Could not start private k6.'
  $stdout=$script:probeProcess.StandardOutput.ReadToEndAsync();$stderr=$script:probeProcess.StandardError.ReadToEndAsync()
  Need ($script:probeProcess.WaitForExit(240000)) 'k6 route child exceeded bounded run.'
  $exit=$script:probeProcess.ExitCode
  Need $script:probeProcess.HasExited 'Tracked child exit not verified.'
  $stdoutText=$stdout.GetAwaiter().GetResult();$stderrText=$stderr.GetAwaiter().GetResult()
  [IO.File]::WriteAllText((Join-Path $private ($label+'-stdout.log')),$stdoutText)
  [IO.File]::WriteAllText((Join-Path $private ($label+'-stderr.log')),$stderrText)
  $script:probeProcess.Dispose();$script:probeProcess=$null
  $hasSummary=Test-Path -LiteralPath $summary -PathType Leaf
  Need ($label -cin @('negative','cas-prepare','cas-stale','cas-confirm','cas-receipt','extras')) 'Unexpected child phase.'
  Write-Host ('k6 bounded exit phase='+$label+' trackedExited=true exit='+$exit+' summaryPresent='+$hasSummary+' category='+(Get-ITExamG1K6ExitCategory $exit $hasSummary $stderrText))
  $stdoutText=$null;$stderrText=$null
  if($label -cin @('cas-prepare','cas-stale','cas-confirm','cas-receipt')){
   $diagnosticOk=Read-ITExamG1CasDiagnostics $console $label $exit $hasSummary
   Need $diagnosticOk 'CAS child diagnostics or known checks failed.'
  }
  Need ($exit -eq 0 -and $hasSummary) 'k6 route child failed.'
 }finally{$psi.EnvironmentVariables.Clear()}
}
try{
 $scope=Scalar @'
SELECT CASE WHEN DB_NAME()=N'ITExam_LoadTest_CI' AND
CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address'))='127.0.0.1'
AND CONVERT(int,SERVERPROPERTY('IsLocalDB'))=0
AND CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName'))=N'SQLEXPRESS'
AND ORIGINAL_LOGIN()=N'ITExamLabClient' AND SUSER_SNAME()=N'ITExamLabClient' AND USER_NAME()=N'ITExamLabClient'
AND CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme'))='SQL'
AND IS_SRVROLEMEMBER('sysadmin')=0 AND IS_MEMBER('db_owner')=0 AND IS_MEMBER('db_ddladmin')=0
AND IS_MEMBER('db_datareader')=1 AND IS_MEMBER('db_datawriter')=1
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'))=N'isolated-staging'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha'))=@sha
AND (SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration')=@migrations
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612260815000_AddLocalLoginThrottle')
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612261525000_AddPracticeDrawingUploadOutbox')
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612261535000_AddPracticeWriterIntentJournal')
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612261545000_AddWrongPracticeSnapshotIdentity')
AND OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U') IS NOT NULL THEN 1 ELSE 0 END
'@ @{ '@sha'=$ApprovedRuntimeSha; '@migrations'=$MigrationCount }
 Need ([int]$scope -eq 1) 'Wrong live SQL identity, marker, source or migration history.'
 $stage='scope-fixture-identity'
 $fixture=@{'@prefix'=$Prefix;'@name'=($Prefix+'_s001');'@exam'=$ExamId;'@topic'=$TopicId;'@lesson'=$LessonId}
 $student=Scalar @'
SELECT u.Id FROM dbo.Users u JOIN dbo.Schools s ON s.Id=u.SchoolId
JOIN dbo.Exams e ON e.Id=@exam AND e.SchoolId=s.Id
JOIN dbo.PracticeTopics p ON p.Id=@topic AND p.SchoolId=s.Id
WHERE s.SchoolCode=@prefix AND u.Username=@name AND u.Role=3 AND u.IsActive=1
AND e.IsPublished=1 AND e.AccessCode IS NULL AND p.IsPublished=1
AND (@lesson=0 OR EXISTS (SELECT 1 FROM dbo.Lessons l WHERE l.Id=@lesson AND l.SchoolId=s.Id AND l.IsPublished=1 AND l.IsLocked=0))
'@ $fixture
 Need ($null -ne $student -and $student -isnot [DBNull] -and [int]$student -gt 0) 'Wrong synthetic school/student/exam/topic/lesson.'
 $student=[int]$student
 $stage='scope-fresh-fixture'
 Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.ExamAttempts WHERE ExamId=@exam OR StudentId=@student' @{'@exam'=$ExamId;'@student'=$student}) -eq 0) 'Probe requires fresh fixture attempts.'
 Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.StudentPractices WHERE TopicId=@topic OR StudentId=@student' @{'@topic'=$TopicId;'@student'=$student}) -eq 0) 'Probe requires fresh fixture practice.'
 $roomKey=HashText ('itexam.room-code.v1:'+ $student.ToString([Globalization.CultureInfo]::InvariantCulture) + ':' + $ExamId.ToString([Globalization.CultureInfo]::InvariantCulture))
 $params=@{'@student'=$student;'@exam'=$ExamId;'@topic'=$TopicId;'@roomKey'=$roomKey}
 $attempts='SELECT Id FROM dbo.ExamAttempts WHERE StudentId=@student OR ExamId=@exam'
 $practices='SELECT Id FROM dbo.StudentPractices WHERE StudentId=@student OR TopicId=@topic'
 $artifacts='SELECT Id FROM dbo.ExamPracticeArtifacts WHERE AttemptId IN ('+$attempts+')'
 $domainQueries=[ordered]@{
  Exam='SELECT * FROM dbo.Exams WHERE Id=@exam ORDER BY Id'
  ExamAttempts='SELECT * FROM dbo.ExamAttempts WHERE StudentId=@student OR ExamId=@exam ORDER BY Id'
  ExamAnswers=('SELECT * FROM dbo.ExamAttemptAnswers WHERE AttemptId IN ('+$attempts+') ORDER BY Id')
  Focus=('SELECT * FROM dbo.ExamFocusEvents WHERE ExamAttemptId IN ('+$attempts+') ORDER BY Id')
  Practice='SELECT * FROM dbo.StudentPractices WHERE StudentId=@student OR TopicId=@topic ORDER BY Id'
  PracticeImages=('SELECT * FROM dbo.StudentPracticeImages WHERE PracticeId IN ('+$practices+') ORDER BY PracticeId')
  Artifacts=('SELECT * FROM dbo.ExamPracticeArtifacts WHERE AttemptId IN ('+$attempts+') ORDER BY Id')
  Capture=('SELECT * FROM dbo.ExamPracticeCaptureJobs WHERE ArtifactId IN ('+$artifacts+') ORDER BY ArtifactId')
  DriveQueue=('SELECT * FROM dbo.PracticeDriveJobs WHERE (Kind IN(2,3,4,6) AND TargetId IN ('+$practices+')) OR (Kind IN(1,5) AND TargetId IN ('+$artifacts+')) ORDER BY Id')
  Grants=('SELECT * FROM dbo.PracticeGradingGrants WHERE StudentId=@student OR ExamAttemptId IN ('+$attempts+') ORDER BY Id')
  Lessons='SELECT * FROM dbo.StudentLessons WHERE StudentId=@student ORDER BY Id'
  Quiz='SELECT * FROM dbo.StudentLessonQuizAttempts WHERE StudentId=@student ORDER BY Id'
  Checkpoints='SELECT * FROM dbo.StudentLessonCheckpoints WHERE StudentId=@student ORDER BY CheckpointId'
  LessonNotes='SELECT * FROM dbo.StudentLessonNotes WHERE StudentId=@student ORDER BY Id'
  Topic='SELECT * FROM dbo.PracticeTopics WHERE Id=@topic ORDER BY Id'
  RoomThrottle='SELECT * FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@roomKey ORDER BY BucketKey'
  DrawingIntents='SELECT * FROM dbo.PracticeDrawingUploadIntents WHERE StudentId=@student ORDER BY RequestId'
  WriterIntents='SELECT * FROM dbo.PracticeWriterIntents WHERE StudentId=@student ORDER BY GenerationId'
  WrongProgress='SELECT * FROM dbo.StudentWrongQuestionProgresses WHERE StudentId=@student ORDER BY Id'
 }
 # Verify the exact digest query shape and schema-derived column/PK metadata
 # before setting any synthetic room code or running any HTTP phase.
 $stage='scope-digest-schema'
 $domainColumns=[ordered]@{
  Exam=@('Exams','Id')
  ExamAttempts=@('ExamAttempts','Id','StudentId','ExamId')
  ExamAnswers=@('ExamAttemptAnswers','Id','AttemptId')
  Focus=@('ExamFocusEvents','Id','ExamAttemptId')
  Practice=@('StudentPractices','Id','StudentId','TopicId')
  PracticeImages=@('StudentPracticeImages','PracticeId')
  Artifacts=@('ExamPracticeArtifacts','Id','AttemptId')
  Capture=@('ExamPracticeCaptureJobs','ArtifactId')
  DriveQueue=@('PracticeDriveJobs','Id','Kind','TargetId')
  Grants=@('PracticeGradingGrants','Id','StudentId','ExamAttemptId')
  Lessons=@('StudentLessons','Id','StudentId')
  Quiz=@('StudentLessonQuizAttempts','Id','StudentId')
  Checkpoints=@('StudentLessonCheckpoints','CheckpointId','StudentId')
  LessonNotes=@('StudentLessonNotes','Id','StudentId')
  Topic=@('PracticeTopics','Id')
  RoomThrottle=@('LocalLoginThrottleBuckets','BucketKey')
  DrawingIntents=@('PracticeDrawingUploadIntents','RequestId','StudentId')
  WriterIntents=@('PracticeWriterIntents','GenerationId','StudentId')
  WrongProgress=@('StudentWrongQuestionProgresses','Id','StudentId','LastPracticedSnapshotAnswerId')
 }
 Need ($domainQueries.Count -eq 19 -and $domainQueries.Count -eq $domainColumns.Count -and @($domainQueries.Keys|Where-Object{$_ -cnotin @($domainColumns.Keys)}).Count -eq 0) 'Digest metadata key coverage mismatch.'
 foreach($name in $domainQueries.Keys){
  $script:probeDigestKey=$name
  $columns=@($domainColumns[$name]);$table=$columns[0];$order=$columns[1]
  Need ($domainQueries[$name] -cmatch ('^SELECT \* FROM dbo\.'+[regex]::Escape($table)+'\b') -and $domainQueries[$name] -cmatch (' ORDER BY '+[regex]::Escape($order)+'$')) 'Digest table/order shape mismatch.'
  foreach($column in $columns[1..($columns.Count-1)]){
   Need ([int](Scalar "SELECT CASE WHEN COL_LENGTH(N'dbo.'+@table,@column) IS NOT NULL THEN 1 ELSE 0 END" @{'@table'=$table;'@column'=$column}) -eq 1) 'Digest schema column missing.'
  }
  Need ([int](Scalar @'
SELECT CASE WHEN EXISTS (
 SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
 JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
 WHERE i.object_id=OBJECT_ID(N'dbo.'+@table,N'U') AND i.is_primary_key=1
 AND ic.key_ordinal>0 AND c.name=@column
) THEN 1 ELSE 0 END
'@ @{'@table'=$table;'@column'=$order}) -eq 1) 'Digest order key is not a schema PK column.'
 }
 $script:probeDigestKey='none'
 Write-Host ('PASS schema-derived digest column and primary-key metadata for '+$domainColumns.Count+' scoped query keys.')
 # The SQL scalar of FOR JSON PATH for no rows may be NULL (or an empty
 # string/array depending on result shape). Only an independently counted
 # empty result can map to canonical N'[]'. Nonempty invalid or discrepant
 # JSON is a hard failure, not a coalesce-to-empty shortcut.
 function Assert-ITExamG1DigestRow([long]$count,[string]$kind,[long]$jsonRows,[string]$digest){
  Need ($count -ge 0 -and $jsonRows -eq $count -and $digest -cmatch '^[0-9A-Fa-f]{64}$') 'Digest scalar/count mismatch.'
  if($count -eq 0){
   Need ($kind -cin @('null','empty','empty-array') -and $digest.ToLowerInvariant() -ceq '5ee9173b1b564e61afd2359a897c180b5ea83875a91a28537df4202aad4b3aa7') 'Empty domain JSON is not canonical.'
  }else{Need ($kind -ceq 'nonempty-array') 'Nonempty domain JSON is not an array.'}
 }
 function Read-ITExamG1DomainDigest([string]$orderedQuery,[hashtable]$parameters){
  $script:probeDigestReason='sql-read';$script:probeDigestCount=-1L;$script:probeDigestJsonRows=-1L;$script:probeDigestKind='none'
  Need ($orderedQuery -cmatch ' ORDER BY [A-Za-z_][A-Za-z0-9_]*$') 'Digest ordered query shape refused.'
  $filtered=[regex]::Replace($orderedQuery,' ORDER BY [A-Za-z_][A-Za-z0-9_]*$','')
  # Same filter twice in one statement on the isolated scoped fixture;
  # return only counts, fixed JSON kind and SQL-side SHA256, never raw JSON.
  $q=@"
SELECT j.MatchCount,j.JsonKind,j.JsonRows,
CASE WHEN j.MatchCount=j.JsonRows AND
 ((j.MatchCount=0 AND j.JsonKind IN(N'null',N'empty',N'empty-array')) OR
  (j.MatchCount>0 AND j.JsonKind=N'nonempty-array'))
 THEN CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varbinary(max),
   CASE WHEN j.MatchCount=0 THEN N'[]' ELSE j.Payload END)),2)
 ELSE NULL END AS DigestHex
FROM (
 SELECT s.MatchCount,s.Payload,s.JsonKind,
  (SELECT COUNT_BIG(*) FROM OPENJSON(CASE WHEN ISJSON(s.Payload)=1 THEN s.Payload ELSE N'[]' END)) AS JsonRows
 FROM (
  SELECT x.MatchCount,x.Payload,
   CASE WHEN x.Payload IS NULL THEN N'null'
        WHEN DATALENGTH(x.Payload)=0 THEN N'empty'
        WHEN DATALENGTH(x.Payload)=4 AND x.Payload=N'[]' THEN N'empty-array'
        WHEN ISJSON(x.Payload)=1 AND DATALENGTH(x.Payload)>4 AND LEFT(x.Payload,1)=N'[' AND RIGHT(x.Payload,1)=N']' THEN N'nonempty-array'
        ELSE N'invalid' END AS JsonKind
  FROM (SELECT (SELECT COUNT_BIG(*) FROM ($filtered) AS CountRows) AS MatchCount,
               ($orderedQuery FOR JSON PATH, INCLUDE_NULL_VALUES) AS Payload) x
 ) s
) j
"@
  $cmd=Command $q $parameters
  try{
   $reader=$cmd.ExecuteReader()
   try{
    Need ($reader.Read() -and $reader.FieldCount -eq 4) 'Digest scalar row missing.'
    $count=$reader.GetInt64(0);$kind=$reader.GetString(1);$jsonRows=$reader.GetInt64(2)
    $script:probeDigestCount=$count;$script:probeDigestJsonRows=$jsonRows;$script:probeDigestKind=$kind
    $script:probeDigestReason='count-shape'
    Need (-not $reader.IsDBNull(3)) 'Digest SQL returned invalid count/JSON shape.'
    $digest=$reader.GetString(3)
    Need (-not $reader.Read() -and -not $reader.NextResult()) 'Unexpected additional digest rows/results.'
    $script:probeDigestReason='canonical-hash'
    Assert-ITExamG1DigestRow $count $kind $jsonRows $digest
    $script:probeDigestReason='none'
    return [pscustomobject]@{count=$count;kind=$kind;digest=$digest.ToLowerInvariant()}
   }finally{$reader.Dispose()}
  }finally{$cmd.Dispose()}
 }
 $stage='scope-sql-json-fixture'
 $script:probeDigestKey='synthetic-json'
 $jsonBase='SELECT * FROM (VALUES (1),(2)) AS Synthetic(Id) WHERE Id<='
 $empty=Read-ITExamG1DomainDigest ($jsonBase+'0 ORDER BY Id') @{}
 $one=Read-ITExamG1DomainDigest ($jsonBase+'1 ORDER BY Id') @{}
 $two=Read-ITExamG1DomainDigest ($jsonBase+'2 ORDER BY Id') @{}
 Need ($empty.count -eq 0 -and $one.count -eq 1 -and $two.count -eq 2 -and
       $empty.digest -cne $one.digest -and $one.digest -cne $two.digest) 'Synthetic SQL JSON cardinality/hash proof failed.'
 Write-Host ('PASS actual scoped SQL JSON scalar fixture empty-kind='+$empty.kind+'; counts 0,1,2; exact canonical empty hash.')
 $script:probeDigestKey='none'
 function DomainDigest{
  $parts=@();$counts=[ordered]@{}
  foreach($name in $domainQueries.Keys){
   $script:probeDigestKey=$name
   $row=Read-ITExamG1DomainDigest $domainQueries[$name] $params
   $counts[$name]=$row.count
   $parts+=($name+':'+$row.count.ToString([Globalization.CultureInfo]::InvariantCulture)+':'+$row.digest)
  }
  $script:probeDigestKey='none'
  Need ($counts.Count -eq $domainQueries.Count) 'Digest query count mismatch.'
  return [pscustomobject]@{digest=(HashText ($parts -join '|'));counts=$counts;queryCount=$counts.Count}
 }
 function SameDomainDigest($a,$b){
  if($a.digest -cne $b.digest -or $a.queryCount -ne $b.queryCount -or $a.counts.Count -ne $b.counts.Count){return $false}
  foreach($key in $a.counts.Keys){if(-not $b.counts.Contains($key) -or $a.counts[$key] -ne $b.counts[$key]){return $false}}
  return $true
 }
 $stage='scope-private-fixture'
 $private=Join-Path $lab ('route-probe-private-'+[Guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $private|Out-Null
 $evidenceDir=Join-Path $report 'route-security'
 Need (-not (Test-Path -LiteralPath $evidenceDir)) 'Route probe evidence already exists.'
 foreach($name in $envNames){$oldEnv[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
 $stage='scope-protected-code'
 $code='qa_route_'+[Guid]::NewGuid().ToString('N')
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=@code WHERE Id=@exam AND AccessCode IS NULL' @{'@code'=$code;'@exam'=$ExamId}) -eq 1) 'Could not set protected synthetic fixture room.'
 $updated=$true
 $stage='scope-initial-domain-digest'
 $before=DomainDigest
 $stage='scope-private-http-config'
 $scopeFile=Join-Path $private 'scope.json'
 [ordered]@{version=1;origin='https://itexam-load.staging.example:18443';webBinding='127.0.0.1:18443:itexam-load.staging.example';
  sqlAddress='127.0.0.1';sqlCatalog='ITExam_LoadTest_CI';marker='isolated-staging';networkIsolation=$true;
  harnessSha=$ApprovedHarnessSha;runtimeSourceSha=$ApprovedRuntimeSha;manifestSha256=$ApprovedManifestSha256;dllSha256=$ApprovedDllSha256;
  prefix=$Prefix;examId=$ExamId;topicId=$TopicId;lessonId=$LessonId;expiresAtUtc=[DateTime]::UtcNow.AddMinutes(10).ToString('o')
 }|ConvertTo-Json -Compress | Set-Content -LiteralPath $scopeFile -Encoding ASCII
 $values=@{TARGET_URL='https://itexam-load.staging.example:18443';STAGING_HOSTS='itexam-load.staging.example';QA_PREFIX=$Prefix;
  STUDENTS='1';EXAM_ID=[string]$ExamId;TOPIC_ID=[string]$TopicId;MODE='exam';LOGIN_WINDOW_SECONDS='30';WORK_SECONDS='25';
  SAVE_EVERY_SECONDS='5';LOADTEST_ROOM_CODE=$code;ROUTE_PROBE_SCOPE_FILE=$scopeFile;
  ROUTE_PROBE_RUNTIME_SHA=$ApprovedRuntimeSha;ROUTE_PROBE_MANIFEST_SHA256=$ApprovedManifestSha256;ROUTE_PROBE_DLL_SHA256=$ApprovedDllSha256;
  K6_NO_USAGE_REPORT='true';K6_INSECURE_SKIP_TLS_VERIFY='false'}
 foreach($name in $values.Keys){SetProbeEnv $name $values[$name]}
 $stage='negative HTTP probe'
 RunProbe (Join-Path $repo 'loadtest\route-security-probe.js') 'negative'
 $stage='negative-domain-digest'
 $after=DomainDigest
 Need (SameDomainDigest $before $after) 'Denied requests changed domain SQL digest.'
 Write-Host 'PASS denied HTTP methods / authentication / CSRF / query filters: unchanged scoped SQL digest.'
 $stage='protected positive exam / CAS prepare HTTP'
 $examScript=Join-Path $repo 'loadtest\g1-route-exam-cas.js'
 SetProbeEnv 'ROUTE_PROBE_EXAM_PHASE' 'prepare'
 RunProbe $examScript 'cas-prepare'
 $stage='CAS prepare SQL attempt count'
 $attemptCount=[int](Scalar 'SELECT COUNT(*) FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student' $params)
 Write-Host ('CAS prepare SQL scoped attempt count='+$attemptCount)
 Need ($attemptCount -eq 1) 'Expected one protected exam attempt.'
 $stage='CAS prepare SQL active status'
 $attemptStatus=[int](Scalar 'SELECT Status FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student' $params)
 Write-Host ('CAS prepare SQL scoped attempt status='+$attemptStatus)
 Need ($attemptStatus -eq 1) 'Expected Doing exam attempt.'
 $attemptId=[int](Scalar 'SELECT Id FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student AND Status=1 AND SubmitTime IS NULL' $params)
 Need ($attemptId -gt 0) 'Expected active protected attempt.'
 $stage='CAS prepare SQL question count'
 $questionIds=@()
 $qcmd=Command 'SELECT TOP (3) QuestionId FROM dbo.ExamQuestions WHERE ExamId=@exam ORDER BY QuestionId' $params
 try{$reader=$qcmd.ExecuteReader();try{while($reader.Read()){$questionIds+=$reader.GetInt32(0)}}finally{$reader.Dispose()}}finally{$qcmd.Dispose()}
 Write-Host ('CAS prepare SQL scoped selected question count='+$questionIds.Count)
 Need ($questionIds.Count -eq 3) 'Expected three exact scoped CAS question IDs.'
 $stage='CAS prepare SQL initial answer rows'
 $casParams=@{'@attempt'=$attemptId;'@qa'=$questionIds[0];'@qb'=$questionIds[1];'@qc'=$questionIds[2]}
 $initialCount=[int](Scalar @'
SELECT COUNT(*) FROM dbo.ExamAttemptAnswers
WHERE AttemptId=@attempt AND
((QuestionId IN (@qa,@qb) AND AnswerRevision=1 AND StudentAnswerJson=N'{"selectedId":"A"}')
 OR (QuestionId=@qc AND AnswerRevision=0 AND StudentAnswerJson IS NULL))
'@ $casParams)
 Write-Host ('CAS prepare SQL exact expected answer row count='+$initialCount)
 Need ($initialCount -eq 3) 'CAS prepare SQL unexpected: missing two committed A revision 1 / fresh sibling.'
 SetProbeEnv 'ROUTE_PROBE_ATTEMPT_ID' ([string]$attemptId)
 SetProbeEnv 'ROUTE_PROBE_QA' ([string]$questionIds[0])
 SetProbeEnv 'ROUTE_PROBE_QB' ([string]$questionIds[1])
 SetProbeEnv 'ROUTE_PROBE_QC' ([string]$questionIds[2])
 $stage='stale different-byte manual batch rejected / full SQL rollback'
 $staleBefore=DomainDigest
 SetProbeEnv 'ROUTE_PROBE_EXAM_PHASE' 'stale'
 RunProbe $examScript 'cas-stale'
 $staleAfter=DomainDigest
 Need (SameDomainDigest $staleBefore $staleAfter) 'Stale manual final-answer batch changed domain SQL digest.'
 $stage='lost ACK exact replay + valid newer revision + fresh sibling submit'
 SetProbeEnv 'ROUTE_PROBE_EXAM_PHASE' 'confirm'
 RunProbe $examScript 'cas-confirm'
 $stage='CAS confirm SQL final answer rows'
 $finalCount=[int](Scalar @'
SELECT COUNT(*) FROM dbo.ExamAttemptAnswers
WHERE AttemptId=@attempt AND
((QuestionId IN (@qa,@qc) AND AnswerRevision=1 AND StudentAnswerJson=N'{"selectedId":"A"}')
 OR (QuestionId=@qb AND AnswerRevision=2 AND StudentAnswerJson=N'{"selectedId":"B"}'))
'@ $casParams)
 Write-Host ('CAS confirm SQL exact expected answer row count='+$finalCount)
 Need ($finalCount -eq 3) 'Lost ACK exact replay / buffered newer answer / fresh sibling revision mismatch.'
 $stage='repeated submit receipt idempotence / SQL digest'
 $receiptBefore=DomainDigest
 SetProbeEnv 'ROUTE_PROBE_EXAM_PHASE' 'receipt'
 RunProbe $examScript 'cas-receipt'
 $receiptAfter=DomainDigest
 Need (SameDomainDigest $receiptBefore $receiptAfter) 'Repeated receipt changed submitted domain SQL digest.'
 @((Get-Content -LiteralPath (Join-Path $private 'cas-prepare-console.log'))+
   (Get-Content -LiteralPath (Join-Path $private 'cas-confirm-console.log'))) |
  Where-Object{$_.StartsWith('ITEXAM_ACK ',[StringComparison]::Ordinal) -or $_.StartsWith('ITEXAM_RECEIPT ',[StringComparison]::Ordinal)} |
  Set-Content -LiteralPath (Join-Path $private 'positive-console.log') -Encoding UTF8
 $stage='explicit positive draw.io and lesson routes'
 RunProbe (Join-Path $repo 'loadtest\g1-route-positive-extras.js') 'extras'
 Need ([int](Scalar "SELECT COUNT(*) FROM dbo.StudentPractices WHERE TopicId=@topic AND StudentId=@student AND AppType=4 AND Status=1 AND AccessMode=2 AND WorkspaceOpenId IS NOT NULL AND NULLIF(CloudFileId,'') IS NULL AND PermissionId IS NULL" $params) -eq 1) 'Expected one draw.io practice with explicit close and same open token.'
 Need ([int](Scalar "SELECT COUNT(*) FROM dbo.PracticeDriveJobs" @{}) -eq 0) 'Unexpected external Drive job.'
 if($LessonId -gt 0){
  Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.StudentLessons WHERE LessonId=@lesson AND StudentId=@student AND Status=1' @{'@lesson'=$LessonId;'@student'=$student}) -eq 1) 'Expected one explicit learning visit.'
 }
 $stage='scoped log leak checks'
 function Assert-NoG1ProbeSecrets([string]$value){
  foreach($secret in @($code,$env:LOADTEST_PASSWORD,$clientPassword,$webPassword,([Uri]::EscapeDataString($env:LOADTEST_PASSWORD)))){
   Need (-not $value.Contains($secret)) 'Synthetic secret in scoped log; evidence withheld.'
  }
 }
 $logRoot=[Environment]::ExpandEnvironmentVariables([string]$website.logFile.directory)
 Need ($website.logFile.enabled -and $website.logFile.logFormat.ToString() -eq 'W3C') 'Site-specific W3C log unavailable.'
 $ownedLogs=Join-Path $logRoot ('W3SVC'+$website.id)
 function Read-OwnedG1Log([string]$path){
  $item=Get-Item -LiteralPath $path
  Need (-not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $item.Length -le 16777216) 'Owned scoped log bound/link invalid.'
  # IIS and metrics logs may be open for append; explicitly allow existing write locks.
  $stream=[IO.File]::Open($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
  try{
   Need ($stream.Length -le 16777216) 'Owned log exceeded bound.'
   $reader=[IO.StreamReader]::new($stream,[Text.Encoding]::UTF8,$true)
   try{return $reader.ReadToEnd()}finally{$reader.Dispose()}
  }finally{$stream.Dispose()}
 }
 $observed=$false
 for($i=0;$i -lt 120 -and -not $observed;$i++){
  foreach($file in @(Get-ChildItem -LiteralPath $ownedLogs -Filter '*.log' -File -ErrorAction SilentlyContinue)){
   $value=Read-OwnedG1Log $file.FullName
   Assert-NoG1ProbeSecrets $value
   if($value -match '\bPOST\s+/Exam/StartExam\b'){$observed=$true}
  }
  if(-not $observed){Start-Sleep -Seconds 1}
 }
 Need $observed 'No actual StartExam W3C log observed; cannot claim log check.'
 $metricFiles=@(Get-ChildItem -LiteralPath (Join-Path $site 'App_Data') -Filter 'itexam-load-metrics.jsonl*' -File)
 foreach($file in @($metricFiles)+@(Get-ChildItem -LiteralPath $private -File)){
  $value=Read-OwnedG1Log $file.FullName
  Assert-NoG1ProbeSecrets $value
 }
 $stage='protected fixture code restoration'
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=NULL WHERE Id=@exam AND AccessCode=@code' @{'@exam'=$ExamId;'@code'=$code}) -eq 1) 'Synthetic room cleanup failed.'
 $updated=$false
 Need ([int](Scalar 'SELECT CASE WHEN AccessCode IS NULL THEN 1 ELSE 0 END FROM dbo.Exams WHERE Id=@exam' @{'@exam'=$ExamId}) -eq 1) 'Synthetic room cleanup was not verified.'
 New-Item -ItemType Directory -Path $evidenceDir|Out-Null
 foreach($name in @('negative-summary.json','cas-prepare-summary.json','cas-stale-summary.json','cas-confirm-summary.json','cas-receipt-summary.json','positive-console.log','extras-summary.json')){
  Copy-Item -LiteralPath (Join-Path $private $name) -Destination $evidenceDir
 }
 [ordered]@{sourceSha=$ApprovedRuntimeSha;harnessSha=$ApprovedHarnessSha;manifestSha256=$ApprovedManifestSha256;
  fixturePrefix=$Prefix;negativeExit=0;positiveExit=0;beforeDomainDigest=$before.digest;afterDenialsDomainDigest=$after.digest;beforeDomainCounts=$before.counts;afterDenialsDomainCounts=$after.counts;domainQueryCount=$before.queryCount;
  domainDigestEqual=$true;staleManualBatchSqlUnchanged=$true;staleManualBefore=$staleBefore.digest;staleManualAfter=$staleAfter.digest;staleManualBeforeCounts=$staleBefore.counts;staleManualAfterCounts=$staleAfter.counts;lostAckExactReplayVerified=$true;newerAnswerAndFreshSiblingVerified=$true;receiptReplaySqlUnchanged=$true;receiptBefore=$receiptBefore.digest;receiptAfter=$receiptAfter.digest;receiptBeforeCounts=$receiptBefore.counts;receiptAfterCounts=$receiptAfter.counts;protectedCodeAbsentFromScopedLogs=$true;fixtureCodeRestored=$true;metricLogCount=$metricFiles.Count;teacherProbe=$true;drawioPositive=$true;lessonPositive=($LessonId -gt 0);
  ackReconciliation='CALLER MUST RUN reconcile.py against positive-console.log before declaring PASS';lessonProbe=($LessonId -gt 0)
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $evidenceDir 'route-probe.json') -Encoding UTF8
 Write-Host 'Route HTTP/digest/log probe passed; positive ACK SQL reconciliation and teardown remain mandatory in the caller.'
}
catch{
 $sqlNumber=0;$errorCursor=$_.Exception
 for($depth=0;$depth -lt 5 -and $null -ne $errorCursor;$depth++){
  if($errorCursor -is [System.Data.SqlClient.SqlException]){$sqlNumber=[int]$errorCursor.Number;break}
  $errorCursor=$errorCursor.InnerException
 }
 $safeKey=if($script:probeDigestKey -ceq 'none' -or $script:probeDigestKey -cin @('Exam','ExamAttempts','ExamAnswers','Focus','Practice','PracticeImages','Artifacts','Capture','DriveQueue','Grants','Lessons','Quiz','Checkpoints','LessonNotes','Topic','RoomThrottle','DrawingIntents','WriterIntents','WrongProgress','synthetic-json')){$script:probeDigestKey}else{'none'}
 $safeReason=if($script:probeDigestReason -cin @('none','sql-read','count-shape','canonical-hash')){$script:probeDigestReason}else{'none'}
 $kind=if($script:probeDigestKind -cin @('none','null','empty','empty-array','nonempty-array','invalid')){$script:probeDigestKind}else{'none'}
 Write-Warning ('Route probe failed at bounded stage: '+$stage+' digestKey='+$safeKey+' reason='+$safeReason+' jsonKind='+$kind+' matchedCount='+$script:probeDigestCount+' jsonRows='+$script:probeDigestJsonRows+' sqlNumber='+$sqlNumber)
 throw 'Route probe failed closed. Private logs are not published; inspect only redacted stage evidence.'
}
finally{
 if($null -ne $script:probeProcess){
  if(-not $script:probeProcess.HasExited){$script:probeProcess.Kill();$script:probeProcess.WaitForExit()}
  $script:probeProcess.Dispose()
 }
 try{
  if($updated){
   Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=NULL WHERE Id=@exam AND AccessCode=@code' @{'@exam'=$ExamId;'@code'=$code}) -eq 1) 'Synthetic room cleanup failed.'
  }
 }finally{
  $connection.Dispose()
  foreach($name in $oldEnv.Keys){[Environment]::SetEnvironmentVariable($name,$oldEnv[$name],'Process')}
  if($private -and (UnderLab $private) -and (Test-Path -LiteralPath $private)){
   Remove-Item -LiteralPath $private -Recurse -Force
  }
 }
}
