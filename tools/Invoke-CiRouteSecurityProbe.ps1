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
Need ($MigrationCount -ge 43 -and $Prefix -cmatch '^lt_[a-z0-9]{3,12}$' -and $ExamId -gt 0 -and $TopicId -gt 0 -and $LessonId -ge 0) 'Invalid synthetic fixture.'
Need ($env:LOADTEST_PASSWORD.Length -ge 12 -and $env:ITEXAM_ROUTE_CLIENT_SQL_PASSWORD -cmatch '^Qa!9[A-F0-9]{64}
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
Need ($builder.DataSource -ceq 'tcp:127.0.0.1,15433' -and $builder.InitialCatalog -ceq 'ITExam_LoadTest_CI' -and
      -not $builder.IntegratedSecurity -and $builder.UserID -ceq 'ITExamLabWeb' -and $builder.Password -cmatch '^Qa!9[A-F0-9]{64}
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
$private=$null;$probeProcess=$null;$updated=$false;$code=$null;$stage='scope'
$oldEnv=@{}
$envNames=@('TARGET_URL','STAGING_HOSTS','QA_PREFIX','STUDENTS','EXAM_ID','TOPIC_ID','MODE','LOGIN_WINDOW_SECONDS',
 'WORK_SECONDS','SAVE_EVERY_SECONDS','LOADTEST_ROOM_CODE','ROUTE_PROBE_SCOPE_FILE','ROUTE_PROBE_RUNTIME_SHA',
 'ROUTE_PROBE_MANIFEST_SHA256','ROUTE_PROBE_DLL_SHA256','K6_NO_USAGE_REPORT','K6_INSECURE_SKIP_TLS_VERIFY')
function SetProbeEnv([string]$name,[string]$value){[Environment]::SetEnvironmentVariable($name,$value,'Process')}
function RunProbe([string]$script,[string]$label){
 $console=Join-Path $private ($label+'-console.log')
 $summary=Join-Path $private ($label+'-summary.json')
 $values=@('run','--log-format=raw','--console-output',$console,'--summary-export',$summary,$script)
 Need (@($values|Where-Object{$_ -match '["\r\n]'}).Count -eq 0) 'Unsafe child argument.'
 $psi=[Diagnostics.ProcessStartInfo]::new()
 $psi.FileName=$k6;$psi.Arguments=($values|ForEach-Object{'"'+$_+'"'}) -join ' '
 $psi.WorkingDirectory=$repo;$psi.UseShellExecute=$false;$psi.CreateNoWindow=$true
 $psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 # k6 never receives either scoped SQL password, an artifact token, GITHUB_ENV or cloud/proxy values.
 $psi.EnvironmentVariables.Clear()
 foreach($key in @('SystemRoot','WINDIR','ComSpec','TEMP','TMP','USERPROFILE','APPDATA','LOCALAPPDATA','SystemDrive',
    'GITHUB_ACTIONS','RUNNER_ENVIRONMENT','LAB_RUNNER_ENV','GITHUB_SHA','LOADTEST_PASSWORD')+$envNames){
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
  [IO.File]::WriteAllText((Join-Path $private ($label+'-stdout.log')),$stdout.GetAwaiter().GetResult())
  [IO.File]::WriteAllText((Join-Path $private ($label+'-stderr.log')),$stderr.GetAwaiter().GetResult())
  $script:probeProcess.Dispose();$script:probeProcess=$null
  Need ($exit -eq 0 -and (Test-Path -LiteralPath $summary)) 'k6 route child failed.'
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
AND OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U') IS NOT NULL THEN 1 ELSE 0 END
'@ @{ '@sha'=$ApprovedRuntimeSha; '@migrations'=$MigrationCount }
 Need ([int]$scope -eq 1) 'Wrong live SQL identity, marker, source or migration history.'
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
  Capture=('SELECT * FROM dbo.ExamPracticeCaptureJobs WHERE ArtifactId IN ('+$artifacts+') ORDER BY Id')
  DriveQueue=('SELECT * FROM dbo.PracticeDriveJobs WHERE (Kind IN(2,3,4,6) AND TargetId IN ('+$practices+')) OR (Kind IN(1,5) AND TargetId IN ('+$artifacts+')) ORDER BY Id')
  Grants=('SELECT * FROM dbo.PracticeGradingGrants WHERE StudentId=@student OR ExamAttemptId IN ('+$attempts+') ORDER BY Id')
  Lessons='SELECT * FROM dbo.StudentLessons WHERE StudentId=@student ORDER BY Id'
  Quiz='SELECT * FROM dbo.StudentLessonQuizAttempts WHERE StudentId=@student ORDER BY Id'
  Checkpoints='SELECT * FROM dbo.StudentLessonCheckpoints WHERE StudentId=@student ORDER BY CheckpointId'
  LessonNotes='SELECT * FROM dbo.StudentLessonNotes WHERE StudentId=@student ORDER BY Id'
  Topic='SELECT * FROM dbo.PracticeTopics WHERE Id=@topic ORDER BY Id'
  RoomThrottle='SELECT * FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@roomKey ORDER BY BucketKey'
 }
 function DomainDigest{
  $parts=@()
  foreach($name in $domainQueries.Keys){
   $q='SELECT CONVERT(varchar(64),HASHBYTES(''SHA2_256'',CONVERT(varbinary(max),('+$domainQueries[$name]+' FOR JSON PATH, INCLUDE_NULL_VALUES))),2)'
   $digest=[string](Scalar $q $params)
   Need ($digest -match '^[0-9A-Fa-f]{64}$') 'Could not digest domain rows.'
   $parts+=($name+':'+$digest.ToLowerInvariant())
  }
  return HashText ($parts -join '|')
 }
 $private=Join-Path $lab ('route-probe-private-'+[Guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $private|Out-Null
 $evidenceDir=Join-Path $report 'route-security'
 Need (-not (Test-Path -LiteralPath $evidenceDir)) 'Route probe evidence already exists.'
 foreach($name in $envNames){$oldEnv[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
 $code='qa_route_'+[Guid]::NewGuid().ToString('N')
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=@code WHERE Id=@exam AND AccessCode IS NULL' @{'@code'=$code;'@exam'=$ExamId}) -eq 1) 'Could not set protected synthetic fixture room.'
 $updated=$true
 $before=DomainDigest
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
 $after=DomainDigest
 Need ($before -ceq $after) 'Denied requests changed domain SQL digest.'
 Write-Host 'PASS denied HTTP methods / authentication / CSRF / query filters: unchanged scoped SQL digest.'
 $stage='protected positive exam'
 RunProbe (Join-Path $repo 'loadtest\exam.js') 'positive'
 Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student' $params) -eq 1) 'Expected one protected exam attempt.'
 $stage='explicit positive draw.io and lesson routes'
 RunProbe (Join-Path $repo 'loadtest\g1-route-positive-extras.js') 'extras'
 Need ([int](Scalar "SELECT COUNT(*) FROM dbo.StudentPractices WHERE TopicId=@topic AND StudentId=@student AND AppType=4 AND Status=1 AND AccessMode=2 AND WorkspaceOpenId IS NOT NULL AND NULLIF(CloudFileId,'') IS NULL AND PermissionId IS NULL" $params) -eq 1) 'Expected one draw.io practice with explicit close and same open token.'
 Need ([int](Scalar "SELECT COUNT(*) FROM dbo.PracticeDriveJobs" @{}) -eq 0) 'Unexpected external Drive job.'
 if($LessonId -gt 0){
  Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.StudentLessons WHERE LessonId=@lesson AND StudentId=@student AND Status=1' @{'@lesson'=$LessonId;'@student'=$student}) -eq 1) 'Expected one explicit learning visit.'
 }
 $stage='scoped log leak checks'
 function Assert-NoG1ProbeSecrets([string]$value){
  foreach($secret in @($code,$env:LOADTEST_PASSWORD,$clientPassword,$webPassword,[Uri]::EscapeDataString($env:LOADTEST_PASSWORD))){
   Need (-not $value.Contains($secret)) 'Synthetic secret in scoped log; evidence withheld.'
  }
 }
 $logRoot=[Environment]::ExpandEnvironmentVariables([string]$website.logFile.directory)
 Need ($website.logFile.enabled -and $website.logFile.logFormat.ToString() -eq 'W3C') 'Site-specific W3C log unavailable.'
 $ownedLogs=Join-Path $logRoot ('W3SVC'+$website.id)
 $observed=$false
 for($i=0;$i -lt 30 -and -not $observed;$i++){
  foreach($file in @(Get-ChildItem -LiteralPath $ownedLogs -Filter '*.log' -File -ErrorAction SilentlyContinue)){
   $value=[IO.File]::ReadAllText($file.FullName)
   Assert-NoG1ProbeSecrets $value
   if($value -match '\bPOST\s+/Exam/StartExam\b'){$observed=$true}
  }
  if(-not $observed){Start-Sleep -Seconds 1}
 }
 Need $observed 'No actual StartExam W3C log observed; cannot claim log check.'
 $metricFiles=@(Get-ChildItem -LiteralPath (Join-Path $site 'App_Data') -Filter 'itexam-load-metrics.jsonl*' -File)
 foreach($file in @($metricFiles)+@(Get-ChildItem -LiteralPath $private -File)){
  $value=[IO.File]::ReadAllText($file.FullName)
  Assert-NoG1ProbeSecrets $value
 }
 $stage='protected fixture code restoration'
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=NULL WHERE Id=@exam AND AccessCode=@code' @{'@exam'=$ExamId;'@code'=$code}) -eq 1) 'Synthetic room cleanup failed.'
 $updated=$false
 Need ([int](Scalar 'SELECT CASE WHEN AccessCode IS NULL THEN 1 ELSE 0 END FROM dbo.Exams WHERE Id=@exam' @{'@exam'=$ExamId}) -eq 1) 'Synthetic room cleanup was not verified.'
 New-Item -ItemType Directory -Path $evidenceDir|Out-Null
 foreach($name in @('negative-summary.json','positive-summary.json','positive-console.log','extras-summary.json')){
  Copy-Item -LiteralPath (Join-Path $private $name) -Destination $evidenceDir
 }
 [ordered]@{sourceSha=$ApprovedRuntimeSha;harnessSha=$ApprovedHarnessSha;manifestSha256=$ApprovedManifestSha256;
  fixturePrefix=$Prefix;negativeExit=0;positiveExit=0;beforeDomainDigest=$before;afterDenialsDomainDigest=$after;
  domainDigestEqual=$true;protectedCodeAbsentFromScopedLogs=$true;fixtureCodeRestored=$true;metricLogCount=$metricFiles.Count;teacherProbe=$true;drawioPositive=$true;lessonPositive=($LessonId -gt 0);
  ackReconciliation='CALLER MUST RUN reconcile.py against positive-console.log before declaring PASS';lessonProbe=($LessonId -gt 0)
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $evidenceDir 'route-probe.json') -Encoding UTF8
 Write-Host 'Route HTTP/digest/log probe passed; positive ACK SQL reconciliation and teardown remain mandatory in the caller.'
}
catch{
 Write-Warning ('Route probe failed at bounded stage: '+$stage)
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
) 'Synthetic fixture/scoped SQL credential unavailable.'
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
$builder=[Data.SqlClient.SqlConnectionStringBuilder]::new([string]$connections[0].connectionString)
Need ($builder.DataSource -ceq 'tcp:127.0.0.1,15433' -and $builder.InitialCatalog -ceq 'ITExam_LoadTest_CI' -and
      $builder.IntegratedSecurity -and -not $builder.AttachDBFilename -and -not $builder.FailoverPartner) 'Wrong live database configuration.'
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
Need ($listeners.Count -eq 1 -and $listeners[0].LocalAddress -ceq '127.0.0.1') 'SQL listener not uniquely loopback.'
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
$connection=[Data.SqlClient.SqlConnection]::new('Data Source=tcp:127.0.0.1,15433;Initial Catalog=ITExam_LoadTest_CI;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Pooling=False;Connect Timeout=8')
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
$private=$null;$probeProcess=$null;$updated=$false;$code=$null;$stage='scope'
$oldEnv=@{}
$envNames=@('TARGET_URL','STAGING_HOSTS','QA_PREFIX','STUDENTS','EXAM_ID','TOPIC_ID','MODE','LOGIN_WINDOW_SECONDS',
 'WORK_SECONDS','SAVE_EVERY_SECONDS','LOADTEST_ROOM_CODE','ROUTE_PROBE_SCOPE_FILE','ROUTE_PROBE_RUNTIME_SHA',
 'ROUTE_PROBE_MANIFEST_SHA256','ROUTE_PROBE_DLL_SHA256','K6_NO_USAGE_REPORT','K6_INSECURE_SKIP_TLS_VERIFY')
function SetProbeEnv([string]$name,[string]$value){[Environment]::SetEnvironmentVariable($name,$value,'Process')}
function RunProbe([string]$script,[string]$label){
 $console=Join-Path $private ($label+'-console.log')
 $summary=Join-Path $private ($label+'-summary.json')
 $args=@('run','--log-format=raw','--console-output',('"'+$console+'"'),'--summary-export',('"'+$summary+'"'),('"'+$script+'"'))
 $script:probeProcess=Start-Process -FilePath $k6 -ArgumentList $args -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $private ($label+'-stdout.log')) -RedirectStandardError (Join-Path $private ($label+'-stderr.log'))
 Need ($script:probeProcess.WaitForExit(240000)) 'k6 route child exceeded bounded run.'
 $exit=$script:probeProcess.ExitCode
 $script:probeProcess.Dispose();$script:probeProcess=$null
 Need ($exit -eq 0 -and (Test-Path -LiteralPath $summary)) 'k6 route child failed.'
}
try{
 $scope=Scalar @'
SELECT CASE WHEN DB_NAME()=N'ITExam_LoadTest_CI' AND
CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address'))='127.0.0.1'
AND CONVERT(int,SERVERPROPERTY('IsLocalDB'))=0
AND CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName'))=N'SQLEXPRESS'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'))=N'isolated-staging'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha'))=@sha
AND (SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration')=@migrations
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612260815000_AddLocalLoginThrottle')
AND OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U') IS NOT NULL THEN 1 ELSE 0 END
'@ @{ '@sha'=$ApprovedRuntimeSha; '@migrations'=$MigrationCount }
 Need ([int]$scope -eq 1) 'Wrong live SQL identity, marker, source or migration history.'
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
  Capture=('SELECT * FROM dbo.ExamPracticeCaptureJobs WHERE ArtifactId IN ('+$artifacts+') ORDER BY Id')
  DriveQueue=('SELECT * FROM dbo.PracticeDriveJobs WHERE (Kind IN(2,3,4,6) AND TargetId IN ('+$practices+')) OR (Kind IN(1,5) AND TargetId IN ('+$artifacts+')) ORDER BY Id')
  Grants=('SELECT * FROM dbo.PracticeGradingGrants WHERE StudentId=@student OR ExamAttemptId IN ('+$attempts+') ORDER BY Id')
  Lessons='SELECT * FROM dbo.StudentLessons WHERE StudentId=@student ORDER BY Id'
  Quiz='SELECT * FROM dbo.StudentLessonQuizAttempts WHERE StudentId=@student ORDER BY Id'
  Checkpoints='SELECT * FROM dbo.StudentLessonCheckpoints WHERE StudentId=@student ORDER BY CheckpointId'
  RoomThrottle='SELECT * FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@roomKey ORDER BY BucketKey'
 }
 function DomainDigest{
  $parts=@()
  foreach($name in $domainQueries.Keys){
   $q='SELECT CONVERT(varchar(64),HASHBYTES(''SHA2_256'',CONVERT(varbinary(max),('+$domainQueries[$name]+' FOR JSON PATH, INCLUDE_NULL_VALUES))),2)'
   $digest=[string](Scalar $q $params)
   Need ($digest -match '^[0-9A-Fa-f]{64}$') 'Could not digest domain rows.'
   $parts+=($name+':'+$digest.ToLowerInvariant())
  }
  return HashText ($parts -join '|')
 }
 $private=Join-Path $lab ('route-probe-private-'+[Guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $private|Out-Null
 $evidenceDir=Join-Path $report 'route-security'
 Need (-not (Test-Path -LiteralPath $evidenceDir)) 'Route probe evidence already exists.'
 foreach($name in $envNames){$oldEnv[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
 $code='qa_route_'+[Guid]::NewGuid().ToString('N')
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=@code WHERE Id=@exam AND AccessCode IS NULL' @{'@code'=$code;'@exam'=$ExamId}) -eq 1) 'Could not set protected synthetic fixture room.'
 $updated=$true
 $before=DomainDigest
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
 $after=DomainDigest
 Need ($before -ceq $after) 'Denied requests changed domain SQL digest.'
 Write-Host 'PASS denied HTTP methods / authentication / CSRF / query filters: unchanged scoped SQL digest.'
 $stage='protected positive exam'
 RunProbe (Join-Path $repo 'loadtest\exam.js') 'positive'
 Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student' $params) -eq 1) 'Expected one protected exam attempt.'
 $stage='scoped log leak checks'
 $logRoot=[Environment]::ExpandEnvironmentVariables([string]$website.logFile.directory)
 Need ($website.logFile.enabled -and $website.logFile.logFormat.ToString() -eq 'W3C') 'Site-specific W3C log unavailable.'
 $ownedLogs=Join-Path $logRoot ('W3SVC'+$website.id)
 $observed=$false
 for($i=0;$i -lt 30 -and -not $observed;$i++){
  foreach($file in @(Get-ChildItem -LiteralPath $ownedLogs -Filter '*.log' -File -ErrorAction SilentlyContinue)){
   $value=[IO.File]::ReadAllText($file.FullName)
   Need (-not $value.Contains($code) -and -not $value.Contains($env:LOADTEST_PASSWORD)) 'Synthetic secret in owned IIS log.'
   if($value -match '\bPOST\s+/Exam/StartExam\b'){$observed=$true}
  }
  if(-not $observed){Start-Sleep -Seconds 1}
 }
 Need $observed 'No actual StartExam W3C log observed; cannot claim log check.'
 $metricFiles=@(Get-ChildItem -LiteralPath (Join-Path $site 'App_Data') -Filter 'itexam-load-metrics.jsonl*' -File)
 foreach($file in @($metricFiles)+@(Get-ChildItem -LiteralPath $private -File)){
  $value=[IO.File]::ReadAllText($file.FullName)
  Need (-not $value.Contains($code) -and -not $value.Contains($env:LOADTEST_PASSWORD)) 'Synthetic secret in scoped application or k6 log.'
 }
 $stage='protected fixture code restoration'
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=NULL WHERE Id=@exam AND AccessCode=@code' @{'@exam'=$ExamId;'@code'=$code}) -eq 1) 'Synthetic room cleanup failed.'
 $updated=$false
 Need ([int](Scalar 'SELECT CASE WHEN AccessCode IS NULL THEN 1 ELSE 0 END FROM dbo.Exams WHERE Id=@exam' @{'@exam'=$ExamId}) -eq 1) 'Synthetic room cleanup was not verified.'
 New-Item -ItemType Directory -Path $evidenceDir|Out-Null
 foreach($name in @('negative-summary.json','positive-summary.json','positive-console.log')){
  Copy-Item -LiteralPath (Join-Path $private $name) -Destination $evidenceDir
 }
 [ordered]@{sourceSha=$ApprovedRuntimeSha;harnessSha=$ApprovedHarnessSha;manifestSha256=$ApprovedManifestSha256;
  fixturePrefix=$Prefix;negativeExit=0;positiveExit=0;beforeDomainDigest=$before;afterDenialsDomainDigest=$after;
  domainDigestEqual=$true;protectedCodeAbsentFromScopedLogs=$true;fixtureCodeRestored=$true;metricLogCount=$metricFiles.Count;
  ackReconciliation='CALLER MUST RUN reconcile.py against positive-console.log before declaring PASS';lessonProbe=($LessonId -gt 0)
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $evidenceDir 'route-probe.json') -Encoding UTF8
 Write-Host 'Route HTTP/digest/log probe passed; positive ACK SQL reconciliation and teardown remain mandatory in the caller.'
}
catch{
 Write-Warning ('Route probe failed at bounded stage: '+$stage)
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
 -and
      $builder.Encrypt -and $builder.TrustServerCertificate -and -not $builder.PersistSecurityInfo -and
      -not $builder.AttachDBFilename -and -not $builder.FailoverPartner) 'Wrong live database configuration.'
$webPassword=[string]$builder.Password
$builder.Password=''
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
Need ($listeners.Count -eq 1 -and $listeners[0].LocalAddress -ceq '127.0.0.1') 'SQL listener not uniquely loopback.'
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
$connection=[Data.SqlClient.SqlConnection]::new('Data Source=tcp:127.0.0.1,15433;Initial Catalog=ITExam_LoadTest_CI;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Pooling=False;Connect Timeout=8')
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
$private=$null;$probeProcess=$null;$updated=$false;$code=$null;$stage='scope'
$oldEnv=@{}
$envNames=@('TARGET_URL','STAGING_HOSTS','QA_PREFIX','STUDENTS','EXAM_ID','TOPIC_ID','MODE','LOGIN_WINDOW_SECONDS',
 'WORK_SECONDS','SAVE_EVERY_SECONDS','LOADTEST_ROOM_CODE','ROUTE_PROBE_SCOPE_FILE','ROUTE_PROBE_RUNTIME_SHA',
 'ROUTE_PROBE_MANIFEST_SHA256','ROUTE_PROBE_DLL_SHA256','K6_NO_USAGE_REPORT','K6_INSECURE_SKIP_TLS_VERIFY')
function SetProbeEnv([string]$name,[string]$value){[Environment]::SetEnvironmentVariable($name,$value,'Process')}
function RunProbe([string]$script,[string]$label){
 $console=Join-Path $private ($label+'-console.log')
 $summary=Join-Path $private ($label+'-summary.json')
 $args=@('run','--log-format=raw','--console-output',('"'+$console+'"'),'--summary-export',('"'+$summary+'"'),('"'+$script+'"'))
 $script:probeProcess=Start-Process -FilePath $k6 -ArgumentList $args -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $private ($label+'-stdout.log')) -RedirectStandardError (Join-Path $private ($label+'-stderr.log'))
 Need ($script:probeProcess.WaitForExit(240000)) 'k6 route child exceeded bounded run.'
 $exit=$script:probeProcess.ExitCode
 $script:probeProcess.Dispose();$script:probeProcess=$null
 Need ($exit -eq 0 -and (Test-Path -LiteralPath $summary)) 'k6 route child failed.'
}
try{
 $scope=Scalar @'
SELECT CASE WHEN DB_NAME()=N'ITExam_LoadTest_CI' AND
CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address'))='127.0.0.1'
AND CONVERT(int,SERVERPROPERTY('IsLocalDB'))=0
AND CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName'))=N'SQLEXPRESS'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'))=N'isolated-staging'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha'))=@sha
AND (SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration')=@migrations
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612260815000_AddLocalLoginThrottle')
AND OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U') IS NOT NULL THEN 1 ELSE 0 END
'@ @{ '@sha'=$ApprovedRuntimeSha; '@migrations'=$MigrationCount }
 Need ([int]$scope -eq 1) 'Wrong live SQL identity, marker, source or migration history.'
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
  Capture=('SELECT * FROM dbo.ExamPracticeCaptureJobs WHERE ArtifactId IN ('+$artifacts+') ORDER BY Id')
  DriveQueue=('SELECT * FROM dbo.PracticeDriveJobs WHERE (Kind IN(2,3,4,6) AND TargetId IN ('+$practices+')) OR (Kind IN(1,5) AND TargetId IN ('+$artifacts+')) ORDER BY Id')
  Grants=('SELECT * FROM dbo.PracticeGradingGrants WHERE StudentId=@student OR ExamAttemptId IN ('+$attempts+') ORDER BY Id')
  Lessons='SELECT * FROM dbo.StudentLessons WHERE StudentId=@student ORDER BY Id'
  Quiz='SELECT * FROM dbo.StudentLessonQuizAttempts WHERE StudentId=@student ORDER BY Id'
  Checkpoints='SELECT * FROM dbo.StudentLessonCheckpoints WHERE StudentId=@student ORDER BY CheckpointId'
  RoomThrottle='SELECT * FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@roomKey ORDER BY BucketKey'
 }
 function DomainDigest{
  $parts=@()
  foreach($name in $domainQueries.Keys){
   $q='SELECT CONVERT(varchar(64),HASHBYTES(''SHA2_256'',CONVERT(varbinary(max),('+$domainQueries[$name]+' FOR JSON PATH, INCLUDE_NULL_VALUES))),2)'
   $digest=[string](Scalar $q $params)
   Need ($digest -match '^[0-9A-Fa-f]{64}$') 'Could not digest domain rows.'
   $parts+=($name+':'+$digest.ToLowerInvariant())
  }
  return HashText ($parts -join '|')
 }
 $private=Join-Path $lab ('route-probe-private-'+[Guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $private|Out-Null
 $evidenceDir=Join-Path $report 'route-security'
 Need (-not (Test-Path -LiteralPath $evidenceDir)) 'Route probe evidence already exists.'
 foreach($name in $envNames){$oldEnv[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
 $code='qa_route_'+[Guid]::NewGuid().ToString('N')
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=@code WHERE Id=@exam AND AccessCode IS NULL' @{'@code'=$code;'@exam'=$ExamId}) -eq 1) 'Could not set protected synthetic fixture room.'
 $updated=$true
 $before=DomainDigest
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
 $after=DomainDigest
 Need ($before -ceq $after) 'Denied requests changed domain SQL digest.'
 Write-Host 'PASS denied HTTP methods / authentication / CSRF / query filters: unchanged scoped SQL digest.'
 $stage='protected positive exam'
 RunProbe (Join-Path $repo 'loadtest\exam.js') 'positive'
 Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student' $params) -eq 1) 'Expected one protected exam attempt.'
 $stage='scoped log leak checks'
 $logRoot=[Environment]::ExpandEnvironmentVariables([string]$website.logFile.directory)
 Need ($website.logFile.enabled -and $website.logFile.logFormat.ToString() -eq 'W3C') 'Site-specific W3C log unavailable.'
 $ownedLogs=Join-Path $logRoot ('W3SVC'+$website.id)
 $observed=$false
 for($i=0;$i -lt 30 -and -not $observed;$i++){
  foreach($file in @(Get-ChildItem -LiteralPath $ownedLogs -Filter '*.log' -File -ErrorAction SilentlyContinue)){
   $value=[IO.File]::ReadAllText($file.FullName)
   Need (-not $value.Contains($code) -and -not $value.Contains($env:LOADTEST_PASSWORD)) 'Synthetic secret in owned IIS log.'
   if($value -match '\bPOST\s+/Exam/StartExam\b'){$observed=$true}
  }
  if(-not $observed){Start-Sleep -Seconds 1}
 }
 Need $observed 'No actual StartExam W3C log observed; cannot claim log check.'
 $metricFiles=@(Get-ChildItem -LiteralPath (Join-Path $site 'App_Data') -Filter 'itexam-load-metrics.jsonl*' -File)
 foreach($file in @($metricFiles)+@(Get-ChildItem -LiteralPath $private -File)){
  $value=[IO.File]::ReadAllText($file.FullName)
  Need (-not $value.Contains($code) -and -not $value.Contains($env:LOADTEST_PASSWORD)) 'Synthetic secret in scoped application or k6 log.'
 }
 $stage='protected fixture code restoration'
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=NULL WHERE Id=@exam AND AccessCode=@code' @{'@exam'=$ExamId;'@code'=$code}) -eq 1) 'Synthetic room cleanup failed.'
 $updated=$false
 Need ([int](Scalar 'SELECT CASE WHEN AccessCode IS NULL THEN 1 ELSE 0 END FROM dbo.Exams WHERE Id=@exam' @{'@exam'=$ExamId}) -eq 1) 'Synthetic room cleanup was not verified.'
 New-Item -ItemType Directory -Path $evidenceDir|Out-Null
 foreach($name in @('negative-summary.json','positive-summary.json','positive-console.log')){
  Copy-Item -LiteralPath (Join-Path $private $name) -Destination $evidenceDir
 }
 [ordered]@{sourceSha=$ApprovedRuntimeSha;harnessSha=$ApprovedHarnessSha;manifestSha256=$ApprovedManifestSha256;
  fixturePrefix=$Prefix;negativeExit=0;positiveExit=0;beforeDomainDigest=$before;afterDenialsDomainDigest=$after;
  domainDigestEqual=$true;protectedCodeAbsentFromScopedLogs=$true;fixtureCodeRestored=$true;metricLogCount=$metricFiles.Count;
  ackReconciliation='CALLER MUST RUN reconcile.py against positive-console.log before declaring PASS';lessonProbe=($LessonId -gt 0)
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $evidenceDir 'route-probe.json') -Encoding UTF8
 Write-Host 'Route HTTP/digest/log probe passed; positive ACK SQL reconciliation and teardown remain mandatory in the caller.'
}
catch{
 Write-Warning ('Route probe failed at bounded stage: '+$stage)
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
) 'Synthetic fixture/scoped SQL credential unavailable.'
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
$builder=[Data.SqlClient.SqlConnectionStringBuilder]::new([string]$connections[0].connectionString)
Need ($builder.DataSource -ceq 'tcp:127.0.0.1,15433' -and $builder.InitialCatalog -ceq 'ITExam_LoadTest_CI' -and
      $builder.IntegratedSecurity -and -not $builder.AttachDBFilename -and -not $builder.FailoverPartner) 'Wrong live database configuration.'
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
Need ($listeners.Count -eq 1 -and $listeners[0].LocalAddress -ceq '127.0.0.1') 'SQL listener not uniquely loopback.'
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
$connection=[Data.SqlClient.SqlConnection]::new('Data Source=tcp:127.0.0.1,15433;Initial Catalog=ITExam_LoadTest_CI;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Pooling=False;Connect Timeout=8')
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
$private=$null;$probeProcess=$null;$updated=$false;$code=$null;$stage='scope'
$oldEnv=@{}
$envNames=@('TARGET_URL','STAGING_HOSTS','QA_PREFIX','STUDENTS','EXAM_ID','TOPIC_ID','MODE','LOGIN_WINDOW_SECONDS',
 'WORK_SECONDS','SAVE_EVERY_SECONDS','LOADTEST_ROOM_CODE','ROUTE_PROBE_SCOPE_FILE','ROUTE_PROBE_RUNTIME_SHA',
 'ROUTE_PROBE_MANIFEST_SHA256','ROUTE_PROBE_DLL_SHA256','K6_NO_USAGE_REPORT','K6_INSECURE_SKIP_TLS_VERIFY')
function SetProbeEnv([string]$name,[string]$value){[Environment]::SetEnvironmentVariable($name,$value,'Process')}
function RunProbe([string]$script,[string]$label){
 $console=Join-Path $private ($label+'-console.log')
 $summary=Join-Path $private ($label+'-summary.json')
 $args=@('run','--log-format=raw','--console-output',('"'+$console+'"'),'--summary-export',('"'+$summary+'"'),('"'+$script+'"'))
 $script:probeProcess=Start-Process -FilePath $k6 -ArgumentList $args -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $private ($label+'-stdout.log')) -RedirectStandardError (Join-Path $private ($label+'-stderr.log'))
 Need ($script:probeProcess.WaitForExit(240000)) 'k6 route child exceeded bounded run.'
 $exit=$script:probeProcess.ExitCode
 $script:probeProcess.Dispose();$script:probeProcess=$null
 Need ($exit -eq 0 -and (Test-Path -LiteralPath $summary)) 'k6 route child failed.'
}
try{
 $scope=Scalar @'
SELECT CASE WHEN DB_NAME()=N'ITExam_LoadTest_CI' AND
CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address'))='127.0.0.1'
AND CONVERT(int,SERVERPROPERTY('IsLocalDB'))=0
AND CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName'))=N'SQLEXPRESS'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'))=N'isolated-staging'
AND CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha'))=@sha
AND (SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration')=@migrations
AND EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612260815000_AddLocalLoginThrottle')
AND OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U') IS NOT NULL THEN 1 ELSE 0 END
'@ @{ '@sha'=$ApprovedRuntimeSha; '@migrations'=$MigrationCount }
 Need ([int]$scope -eq 1) 'Wrong live SQL identity, marker, source or migration history.'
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
  Capture=('SELECT * FROM dbo.ExamPracticeCaptureJobs WHERE ArtifactId IN ('+$artifacts+') ORDER BY Id')
  DriveQueue=('SELECT * FROM dbo.PracticeDriveJobs WHERE (Kind IN(2,3,4,6) AND TargetId IN ('+$practices+')) OR (Kind IN(1,5) AND TargetId IN ('+$artifacts+')) ORDER BY Id')
  Grants=('SELECT * FROM dbo.PracticeGradingGrants WHERE StudentId=@student OR ExamAttemptId IN ('+$attempts+') ORDER BY Id')
  Lessons='SELECT * FROM dbo.StudentLessons WHERE StudentId=@student ORDER BY Id'
  Quiz='SELECT * FROM dbo.StudentLessonQuizAttempts WHERE StudentId=@student ORDER BY Id'
  Checkpoints='SELECT * FROM dbo.StudentLessonCheckpoints WHERE StudentId=@student ORDER BY CheckpointId'
  RoomThrottle='SELECT * FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@roomKey ORDER BY BucketKey'
 }
 function DomainDigest{
  $parts=@()
  foreach($name in $domainQueries.Keys){
   $q='SELECT CONVERT(varchar(64),HASHBYTES(''SHA2_256'',CONVERT(varbinary(max),('+$domainQueries[$name]+' FOR JSON PATH, INCLUDE_NULL_VALUES))),2)'
   $digest=[string](Scalar $q $params)
   Need ($digest -match '^[0-9A-Fa-f]{64}$') 'Could not digest domain rows.'
   $parts+=($name+':'+$digest.ToLowerInvariant())
  }
  return HashText ($parts -join '|')
 }
 $private=Join-Path $lab ('route-probe-private-'+[Guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $private|Out-Null
 $evidenceDir=Join-Path $report 'route-security'
 Need (-not (Test-Path -LiteralPath $evidenceDir)) 'Route probe evidence already exists.'
 foreach($name in $envNames){$oldEnv[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
 $code='qa_route_'+[Guid]::NewGuid().ToString('N')
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=@code WHERE Id=@exam AND AccessCode IS NULL' @{'@code'=$code;'@exam'=$ExamId}) -eq 1) 'Could not set protected synthetic fixture room.'
 $updated=$true
 $before=DomainDigest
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
 $after=DomainDigest
 Need ($before -ceq $after) 'Denied requests changed domain SQL digest.'
 Write-Host 'PASS denied HTTP methods / authentication / CSRF / query filters: unchanged scoped SQL digest.'
 $stage='protected positive exam'
 RunProbe (Join-Path $repo 'loadtest\exam.js') 'positive'
 Need ([int](Scalar 'SELECT COUNT(*) FROM dbo.ExamAttempts WHERE ExamId=@exam AND StudentId=@student' $params) -eq 1) 'Expected one protected exam attempt.'
 $stage='scoped log leak checks'
 $logRoot=[Environment]::ExpandEnvironmentVariables([string]$website.logFile.directory)
 Need ($website.logFile.enabled -and $website.logFile.logFormat.ToString() -eq 'W3C') 'Site-specific W3C log unavailable.'
 $ownedLogs=Join-Path $logRoot ('W3SVC'+$website.id)
 $observed=$false
 for($i=0;$i -lt 30 -and -not $observed;$i++){
  foreach($file in @(Get-ChildItem -LiteralPath $ownedLogs -Filter '*.log' -File -ErrorAction SilentlyContinue)){
   $value=[IO.File]::ReadAllText($file.FullName)
   Need (-not $value.Contains($code) -and -not $value.Contains($env:LOADTEST_PASSWORD)) 'Synthetic secret in owned IIS log.'
   if($value -match '\bPOST\s+/Exam/StartExam\b'){$observed=$true}
  }
  if(-not $observed){Start-Sleep -Seconds 1}
 }
 Need $observed 'No actual StartExam W3C log observed; cannot claim log check.'
 $metricFiles=@(Get-ChildItem -LiteralPath (Join-Path $site 'App_Data') -Filter 'itexam-load-metrics.jsonl*' -File)
 foreach($file in @($metricFiles)+@(Get-ChildItem -LiteralPath $private -File)){
  $value=[IO.File]::ReadAllText($file.FullName)
  Need (-not $value.Contains($code) -and -not $value.Contains($env:LOADTEST_PASSWORD)) 'Synthetic secret in scoped application or k6 log.'
 }
 $stage='protected fixture code restoration'
 Need ((NonQuery 'UPDATE dbo.Exams SET AccessCode=NULL WHERE Id=@exam AND AccessCode=@code' @{'@exam'=$ExamId;'@code'=$code}) -eq 1) 'Synthetic room cleanup failed.'
 $updated=$false
 Need ([int](Scalar 'SELECT CASE WHEN AccessCode IS NULL THEN 1 ELSE 0 END FROM dbo.Exams WHERE Id=@exam' @{'@exam'=$ExamId}) -eq 1) 'Synthetic room cleanup was not verified.'
 New-Item -ItemType Directory -Path $evidenceDir|Out-Null
 foreach($name in @('negative-summary.json','positive-summary.json','positive-console.log')){
  Copy-Item -LiteralPath (Join-Path $private $name) -Destination $evidenceDir
 }
 [ordered]@{sourceSha=$ApprovedRuntimeSha;harnessSha=$ApprovedHarnessSha;manifestSha256=$ApprovedManifestSha256;
  fixturePrefix=$Prefix;negativeExit=0;positiveExit=0;beforeDomainDigest=$before;afterDenialsDomainDigest=$after;
  domainDigestEqual=$true;protectedCodeAbsentFromScopedLogs=$true;fixtureCodeRestored=$true;metricLogCount=$metricFiles.Count;
  ackReconciliation='CALLER MUST RUN reconcile.py against positive-console.log before declaring PASS';lessonProbe=($LessonId -gt 0)
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $evidenceDir 'route-probe.json') -Encoding UTF8
 Write-Host 'Route HTTP/digest/log probe passed; positive ACK SQL reconciliation and teardown remain mandatory in the caller.'
}
catch{
 Write-Warning ('Route probe failed at bounded stage: '+$stage)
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
