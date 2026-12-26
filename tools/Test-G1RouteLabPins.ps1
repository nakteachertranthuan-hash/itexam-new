# Offline validation fixtures only. No SQL, network, artifact credentials, IIS or runtime execution.
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'G1RouteLabPins.ps1')
function Reject-G1Fixture([string]$name,[scriptblock]$action){
 $rejected=$false;try{& $action}catch{$rejected=$true}
 if(-not $rejected){throw "Unsafe guard fixture accepted: $name"}
}
$ids=@(
 '202611130411486_InitialItExamV2Schema',
 '202611170333279_AddExamAccessCode',
 '202611171843000_AddStudentPracticeGrading',
 '202611200403091_AddSubjectAndTeacherClassScope',
 '202611250226060_AddExamQuestionMatrix',
 '202611250234240_AddAttemptAnswerMaxScore',
 '202611250449082_AddExamSchoolAssignmentAudit',
 '202611250800000_AddExamPracticeArtifacts',
 '202611251700000_AddUserActivationCode',
 '202611260205000_AddStudentClassHistoryAndClassSnapshots',
 '202611260230000_AddLessonLearningPathAndQuiz',
 '202611260430000_AddUserAvatarKey',
 '202611260520000_AddPasswordResetTokens',
 '202611260830000_AddExamAttemptAnswerIsFlagged',
 '202611260930000_AddStudentWrongQuestionProgress',
 '202611261015000_AddQuestionIssueReports',
 '202611261130000_AddStudentLessonNotes',
 '202611261200000_AddLoginDeviceTransfers',
 '202611270010000_AddStudentPracticeImages',
 '202611270020000_AddStudentPracticeWorkspaceOpenId',
 '202611280010000_AddPracticeStorageV2',
 '202611280020000_AddPracticeGradingGrants',
 '202611290010000_AddUserGoogleLinkPromptHandled',
 '202612030010000_AddExamAttemptQuestionSnapshot',
 '202612050010000_AddExamAttemptTeacherGrade',
 '202612050020000_AddExamPracticeDriveLock',
 '202612050030000_AddExamPracticeVerification',
 '202612050040000_AddExamAttemptVoid',
 '202612050050000_SyncLinkedGoogleAccountEmails',
 '202612061913297_AddExamPracticeCaptureOutbox',
 '202612071745000_AddPracticeInstructionFile',
 '202612071746000_AddUploadedStarterTemplates',
 '202612090010000_EnforceUniqueActiveExamAttempt',
 '202612091556146_AddPracticeDriveQueue',
 '202612100010000_ExpandExamScorePrecision',
 '202612100430000_AddLessonLock',
 '202612101500000_AddClassMaxStudents',
 '202612140443520_AddInteractiveHtmlLessons',
 '202612140456100_AddStudentLessonCheckpoints',
 '202612140500420_AddVideoLessons',
 '202612240243030_AddExamFocusMonitoring',
 '202612250000000_AddExamResultPolicyAndAnswerRevision',
 '202612260815000_AddLocalLoginThrottle'
)
Assert-ITExamG1IdList $ids
Assert-ITExamG1IdList ($ids+@('202612260900000_TestOnlyLater'))
Reject-G1Fixture 'historical subset' {Assert-ITExamG1IdList @($ids[0..41])}
Reject-G1Fixture 'duplicate migration' {Assert-ITExamG1IdList ($ids+@($ids[-1]))}
Reject-G1Fixture 'wrong ordered source' {Assert-ITExamG1SameIds ($ids[0..41]+@('202612260900000_TestOnlyLater')) $ids}
Assert-ITExamG1SameIds $ids $ids
foreach($bad in @('../escape','/absolute','site-overlay/bin/../../x','site-overlay/bin/a.dll:stream','site-overlay/bin/CON.txt',
 'site-overlay/bin/trailing.','site-overlay/bin/space /a','site-overlay\bin\a.dll')){
 Reject-G1Fixture 'archive traversal/reserved path' {Assert-ITExamG1ArchivePath $bad}
}
Assert-ITExamG1OverlayPath 'site-overlay/bin/itexam-v2.dll'
foreach($bad in @('site-overlay/Web.config','site-overlay/Views/Web.config','site-overlay/App_Data/key_SA.json','site-overlay/bin/connectionStrings.config','site-overlay/bin/a.pfx')){
 Reject-G1Fixture 'private overlay entry' {Assert-ITExamG1OverlayPath $bad}
}
Reject-G1Fixture 'case collision' {Assert-ITExamG1UniquePaths @('site-overlay/bin/A.dll','site-overlay/bin/a.dll')}
Assert-ITExamG1ZipEntryShape ([pscustomobject]@{Length=3;ExternalAttributes=0}) 3
Reject-G1Fixture 'ZIP symlink' {Assert-ITExamG1ZipEntryShape ([pscustomobject]@{Length=3;ExternalAttributes=-1610612736}) 3}
Reject-G1Fixture 'ZIP reparse' {Assert-ITExamG1ZipEntryShape ([pscustomobject]@{Length=3;ExternalAttributes=1024}) 3}
Reject-G1Fixture 'ZIP size mismatch' {Assert-ITExamG1ZipEntryShape ([pscustomobject]@{Length=4;ExternalAttributes=0}) 3}
Reject-G1Fixture 'ZIP oversized' {Assert-ITExamG1ZipEntryShape ([pscustomobject]@{Length=104857601;ExternalAttributes=0}) 104857601}
$baseSql="CREATE TABLE dbo.SyntheticFixture(Id int NOT NULL);"+[Environment]::NewLine+($ids|ForEach-Object{'-- '+$_} | Out-String)
Assert-ITExamG1SqlSafety $baseSql $ids
foreach($bad in @('USE master','CREATE LOGIN x WITH PASSWORD=''dummy''','GRANT CONTROL SERVER TO x','GO 3','EXEC xp_cmdshell ''x''',
 'SELECT * FROM OPENROWSET(''x'',''y'',''z'')','SELECT STRING_AGG(a,'','') FROM t','SELECT * FROM nhtuymh5_real.dbo.x')){
 Reject-G1Fixture 'unsafe SQL' {Assert-ITExamG1SqlSafety ($baseSql+[Environment]::NewLine+$bad) $ids}
}
$fakeHex='a'*64;$fakeCommit='b'*40
$fixture=[ordered]@{version=1;approved=$true;repository='nakteachertranthuan-hash/itexam-new';repository_id=1471092931;
 lab_ref='refs/heads/refactor/technical-audit-g1-route-lab';candidate=@{source_commit=$fakeCommit;source_tree=$fakeCommit;
  head_branch='refactor/technical-audit-next-integrated';run_id=1;run_attempt=1;test_count=1130;test_passed=1130;
  nunit=@{id=11;name='itexam-next-integrated-nunit-results';zip_sha256=$fakeHex;zip_bytes=100;xml_sha256=$fakeHex;xml_bytes=150}};
 runtime=@{id=12;name='itexam-qa-overlay-g1';zip_sha256=$fakeHex;zip_bytes=200;manifest_sha256=$fakeHex;manifest_bytes=100;
  dll_sha256=$fakeHex;dll_bytes=124;files_count=2;overlay_count=2;total_bytes=222;review_paths=@()};
 schema=@{id=13;name='itexam-g1-static-schema';zip_sha256=$fakeHex;zip_bytes=150;manifest_sha256=$fakeHex;manifest_bytes=100;
  sql_sha256=$fakeHex;sql_bytes=200;ids_sha256=$fakeHex;ids_bytes=100;migration_ids=$ids;generator_sha256=$fakeHex;generator_blob_sha=$fakeCommit};
 supplements=@(foreach($path in @('Web.config','Views/Web.config','Resources/logo.png')){
  @{path=$path;git_blob_sha=$fakeCommit;sha256=$fakeHex;bytes=100}
 });k6_exe_sha256=$fakeHex}
$serialized=$fixture|ConvertTo-Json -Depth 10
function New-G1FakeLock{return $serialized|ConvertFrom-Json}
Assert-ITExamG1LockShape (New-G1FakeLock)
$bad=New-G1FakeLock;$bad.approved=$false;Reject-G1Fixture 'unapproved lock' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.candidate.head_branch='master';Reject-G1Fixture 'master candidate' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.candidate.nunit.name='itexam-nunit-results';Reject-G1Fixture 'wrong CI artifact' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.candidate.test_passed=1129;Reject-G1Fixture 'failed test' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.runtime.zip_sha256='x';Reject-G1Fixture 'wrong ZIP hash' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.runtime.zip_bytes=200000000;Reject-G1Fixture 'ZIP cap' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.schema.migration_ids=@($ids[0..41]);Reject-G1Fixture 'historical only schema' {Assert-ITExamG1LockShape $bad}
$bad=New-G1FakeLock;$bad.supplements[0].path='AppSettings.config';Reject-G1Fixture 'unreviewed source path' {Assert-ITExamG1LockShape $bad}
$example=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'g1-route-lab-candidate.lock.example.json') -Raw|ConvertFrom-Json
Reject-G1Fixture 'example is intentionally refused' {Assert-ITExamG1LockShape $example}
if(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'g1-route-lab-candidate.lock.json')){throw 'Offline tooling branch must not contain a live approved lock.'}
Write-Host 'PASS G1 pure guard fixtures: exact ordered IDs, lock, artifact size/path/link/collision and SQL safety; no live setup.'

# Parse only function AST definitions; do not source or run the live harness.
$tokens=$null;$errors=$null
$labAst=[System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'Invoke-G1RouteLab.ps1'),[ref]$tokens,[ref]$errors)
if($errors.Count -ne 0){throw 'Live lab parse failed.'}
$testNames=@('Assert-ITExamG1CleanupRelease','Get-ITExamG1TrackedWorkerKey','TrackedOwnedWorkersExited','Remove-ITExamG1OwnedFirewall','Remove-ITExamG1OwnedHostCert','Remove-ITExamG1PrivateFiles')
foreach($name in $testNames){
 $matches=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($matches.Count -ne 1){throw 'Expected one reviewed cleanup test function.'}
 . ([scriptblock]::Create($matches[0].Extent.Text))
}
Assert-ITExamG1CleanupRelease $true $true
foreach($name in @('Remove-ITExamG1OwnedFirewall','Remove-ITExamG1OwnedHostCert','Remove-ITExamG1PrivateFiles')){
 # Neither action is permitted if either independently verified shutdown is missing.
 foreach($pair in @('01','10','00')){
  $refused=$false
  try{& $name ($pair[0] -eq '1') ($pair[1] -eq '1')}
  catch{
   if($_.Exception.Message -cne 'Retain owned isolation and supporting files until exact worker/site/pool removal and SQL stop are verified.'){throw}
   $refused=$true
  }
  if(-not $refused){throw 'Unsafe cleanup release accepted.'}
 }
}
$a=[pscustomobject]@{id=1234;ticks=100};$b=[pscustomobject]@{id=1234;ticks=200}
$ak=Get-ITExamG1TrackedWorkerKey $a;$bk=Get-ITExamG1TrackedWorkerKey $b
if($ak -ceq $bk){throw 'PID reuse erased tracked identity.'}
$tracked=@{};$tracked[$ak]=$a;$tracked[$bk]=$b
# Pure process identity mock: never call real Get-Process/Stop-Process or CIM.
$script:fakeProcessTicks=200
function ReadExactOsProcess([int]$workerId){
 if($workerId -ne 1234){throw 'Unexpected process mock access.'}
 if($script:fakeProcessTicks -eq 0){return $null}
 return [pscustomobject]@{ticks=$script:fakeProcessTicks}
}
if(TrackedOwnedWorkersExited $tracked){throw 'Old PID reused by still-tracked worker was treated as exited.'}
$script:fakeProcessTicks=300
if(-not (TrackedOwnedWorkersExited $tracked)){throw 'Unrelated reused PID was mistaken for tracked worker.'}
$script:fakeProcessTicks=0
if(-not (TrackedOwnedWorkersExited $tracked)){throw 'Absent tracked identities were not accepted.'}
foreach($name in @('Remove-ITExamG1OwnedIis','Remove-ITExamG1OwnedSql','Remove-ITExamG1OwnedFirewall','Remove-ITExamG1OwnedHostCert','Remove-ITExamG1PrivateFiles','TrackedOwnedWorkersExited')){
 $f=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($f.Count -ne 1 -or $f[0].Extent.Text -match '(?i)\bStop-Process\b|\btaskkill\b|\.Kill\s*\('){throw 'Cleanup may not kill any OS PID.'}
}
Write-Host 'PASS offline fail-closed shutdown policy, PID reuse identity and no cleanup process-kill guards.'

# Pure permission-proof policy fixtures: no SQL login creation or DB connection.
function Need($ok,[string]$message){if(-not $ok){throw $message}}
# Pure pool-first invariant tests. No IIS or real process access; the earlier
# ReadExactOsProcess mock is still active, with tracked synthetic PID identities.
foreach($name in @('Assert-ITExamG1DrainSnapshot','Test-ITExamG1DrainComplete','Assert-ITExamG1SiteStopTransition')){
 $matches=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($matches.Count -ne 1){throw 'Expected one reviewed pool drain test function.'}
 . ([scriptblock]::Create($matches[0].Extent.Text))
}
$initial=[pscustomobject]@{site='Started';pool='Started';shutdown=90;startup=90;ids=@(1234)}
$drained=[pscustomobject]@{site='Started';pool='Stopped';shutdown=90;startup=90;ids=@()}
Assert-ITExamG1DrainSnapshot $initial $drained 'Started'
if(-not (Test-ITExamG1DrainComplete $drained $tracked)){throw 'Known pool-first drain refused.'}
$script:fakeProcessTicks=200
if(Test-ITExamG1DrainComplete $drained $tracked){throw 'Pool drain accepted live tracked worker.'}
$script:fakeProcessTicks=0
$drained.ids=@(1234)
if(Test-ITExamG1DrainComplete $drained $tracked){throw 'Pool drain accepted current MWA worker.'}
$drained.ids=@();$drained.pool='Stopping'
if(Test-ITExamG1DrainComplete $drained $tracked){throw 'Pool drain accepted non-stopped state.'}
$drained.pool='Stopped';$drained.site='Stopped'
Reject-G1Fixture 'site changed during pool drain' {Assert-ITExamG1DrainSnapshot $initial $drained 'Started'}
Assert-ITExamG1DrainSnapshot $initial $drained 'Stopped'
$drained.site='Stopping';Assert-ITExamG1SiteStopTransition $initial $drained $tracked
$drained.ids=@(1234)
Reject-G1Fixture 'site transition MWA worker appeared' {Assert-ITExamG1SiteStopTransition $initial $drained $tracked}
$drained.ids=@();$drained.pool='Started'
Reject-G1Fixture 'site transition pool restarted' {Assert-ITExamG1SiteStopTransition $initial $drained $tracked}
$drained.pool='Stopped';$drained.site='Starting'
Reject-G1Fixture 'site transition unexpected restart' {Assert-ITExamG1SiteStopTransition $initial $drained $tracked}
$drained.site='Stopped';$drained.shutdown=91
Reject-G1Fixture 'site transition limits changed' {Assert-ITExamG1SiteStopTransition $initial $drained $tracked}
Reject-G1Fixture 'worker limit changed during pool drain' {Assert-ITExamG1DrainSnapshot $initial $drained 'Stopped'}
$drainFn=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Remove-ITExamG1OwnedIis'},$true))
$body=$drainFn[0].Extent.Text
$poolStop=$body.IndexOf('Stop-WebAppPool -Name $pool')
$siteStop=$body.IndexOf('Stop-WebSite -Name $pool')
$siteRemove=$body.IndexOf('Remove-WebSite -Name $pool')
$poolRemove=$body.IndexOf('Remove-WebAppPool -Name $pool')
if(-not ($poolStop -ge 0 -and $poolStop -lt $siteStop -and $siteStop -lt $siteRemove -and $siteRemove -lt $poolRemove)){throw 'Pool-first teardown source order refused.'}
Write-Host 'PASS offline pool drain invariants: site/limits unchanged, stopped pool, zero MWA, tracked PID/start exit, pool-first source order; no IIS operations.'

foreach($name in @('Assert-ITExamG1CleanupFields','Assert-ITExamG1CleanupServerRow','Assert-ITExamG1CleanupMarkedRow','Assert-ITExamG1CleanupMsdbRow')){
 $matches=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($matches.Count -ne 1){throw 'Expected one reviewed pure cleanup permission function.'}
 . ([scriptblock]::Create($matches[0].Extent.Text))
}
$server=[pscustomobject]@{OriginalLogin='ITExamLabCleanup';ServerLogin='ITExamLabCleanup';AuthScheme='SQL';Sysadmin=0;ControlServer=0;AlterDatabase=0;AlterLogin=1;ViewDb=1;ModelAccess=0;OtherDb=0;DisabledSa=1;ControlMaster=0;ServerRoles=0;OtherDirectGrants=0}
$approvedSha='a'*40
$marked=[pscustomobject]@{UserIdentity='ITExamLabCleanup';ControlMarkedDb=1;DbOwner=0;DdlAdmin=0;DbRoles=0;OtherDbGrants=0;Marker='isolated-staging';SourceSha=$approvedSha}
$msdb=[pscustomobject]@{UserIdentity='ITExamLabCleanup';AlterUsers=1;ControlMsdb=0;DbOwner=0;DdlAdmin=0;DbRoles=0;OtherDbGrants=0}
Assert-ITExamG1CleanupServerRow $server
Assert-ITExamG1CleanupMarkedRow $marked $approvedSha
Assert-ITExamG1CleanupMsdbRow $msdb
foreach($field in @('Sysadmin','ControlServer','AlterDatabase','ModelAccess','OtherDb','ControlMaster','ServerRoles','OtherDirectGrants')){
 $bad=$server|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.$field=1
 Reject-G1Fixture ('cleanup excessive server proof '+$field) {Assert-ITExamG1CleanupServerRow $bad}
}
foreach($field in @('AlterLogin','ViewDb','DisabledSa')){
 $bad=$server|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.$field=0
 Reject-G1Fixture ('cleanup missing server proof '+$field) {Assert-ITExamG1CleanupServerRow $bad}
}
$bad=$server|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.AuthScheme='NTLM'
Reject-G1Fixture 'cleanup wrong SQL auth scheme' {Assert-ITExamG1CleanupServerRow $bad}
$bad=$server|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.PSObject.Properties.Remove('ControlServer')
Reject-G1Fixture 'cleanup missing server metadata' {Assert-ITExamG1CleanupServerRow $bad}
foreach($field in @('DbOwner','DdlAdmin','DbRoles','OtherDbGrants')){
 $bad=$marked|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.$field=1
 Reject-G1Fixture ('cleanup excessive marked proof '+$field) {Assert-ITExamG1CleanupMarkedRow $bad $approvedSha}
}
$bad=$marked|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.ControlMarkedDb=0
Reject-G1Fixture 'cleanup missing exact CONTROL' {Assert-ITExamG1CleanupMarkedRow $bad $approvedSha}
$bad=$marked|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.SourceSha='b'*40
Reject-G1Fixture 'cleanup wrong runtime marker' {Assert-ITExamG1CleanupMarkedRow $bad $approvedSha}
$bad=$marked|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.Marker='other'
Reject-G1Fixture 'cleanup wrong isolated marker' {Assert-ITExamG1CleanupMarkedRow $bad $approvedSha}
foreach($field in @('ControlMsdb','DbOwner','DdlAdmin','DbRoles','OtherDbGrants')){
 $bad=$msdb|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.$field=1
 Reject-G1Fixture ('cleanup excessive msdb proof '+$field) {Assert-ITExamG1CleanupMsdbRow $bad}
}
$bad=$msdb|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.AlterUsers=0
Reject-G1Fixture 'cleanup missing exact msdb ALTER ANY USER' {Assert-ITExamG1CleanupMsdbRow $bad}
$labSource=$labAst.Extent.Text
$expectedGrants=@('GRANT ALTER ANY LOGIN TO [ITExamLabCleanup]','GRANT CONTROL ON DATABASE::[ITExam_LoadTest_CI] TO [ITExamLabCleanup]','GRANT ALTER ANY USER TO [ITExamLabCleanup]')
foreach($grant in $expectedGrants){
 if(([regex]::Matches($labSource,[regex]::Escape($grant))).Count -ne 1){throw 'Exact cleanup grant literal missing or duplicated.'}
}
$actualGrants=@([regex]::Matches($labSource,'(?i)GRANT [^;\r\n]+ TO \[ITExamLabCleanup\]')|ForEach-Object{$_.Value})
if($actualGrants.Count -ne 3 -or @($actualGrants|Where-Object{$_ -cnotin $expectedGrants}).Count -ne 0){throw 'Cleanup grant set widened.'}
$teardown=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Remove-ITExamG1OwnedSql'},$true))
if($teardown.Count -ne 1 -or $teardown[0].Extent.Text -match '\bRestart-Service\b' -or $teardown[0].Extent.Text -notmatch '\bALTER LOGIN \[ITExamLabCleanup\] DISABLE;'){throw 'Cleanup must not restart into Windows-only mode or omit disabling its dedicated login.'}
Write-Host 'PASS offline exact teardown-only SQL permission policy, missing/broad rights and marker refusals; exact grant set, no mixed-mode restart; no SQL execution.'

foreach($name in @('PythonProcess','PrivateWebConfig','Config')){
 $f=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($f.Count -ne 1 -or $f[0].Extent.Text -match '(?i)cleanupPassword|ITExamLabCleanup'){throw 'Teardown-only identity must not enter runtime config or child environment.'}
}
$connectionFn=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'ConnCleanup'},$true))
if($connectionFn.Count -ne 1 -or $connectionFn[0].Extent.Text -cnotmatch 'tcp:127\.0\.0\.1,15433' -or $connectionFn[0].Extent.Text -match '(?i)Integrated Security\x27\]\s*=\s*\$true|\$env:|SetEnvironmentVariable'){throw 'Unexpected teardown login connection scope or credential export.'}
Write-Host 'PASS offline teardown credential isolated from runtime config/child env, fixed SQL-auth loopback only.'

# SQL service ownership policy: pure state rows and mocked teardown actions.
# Never invoke real registry/SCM/CIM/process operations in this fixture.
foreach($name in @('Assert-ITExamG1SqlStateIdentity','Confirm-ITExamG1OwnedSqlState','Test-ITExamG1OwnedSqlStopped','Remove-ITExamG1OwnedSql')){
 $matches=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($matches.Count -ne 1){throw 'Expected exact SQL ownership fixture function.'}
 . ([scriptblock]::Create($matches[0].Extent.Text))
}
$owned=[pscustomobject]@{instance='MSSQL16.SQLEXPRESS';name='MSSQL$SQLEXPRESS';image='owned-sql-image';exe='owned-sql-exe';state='Running';id=1234;ticks=200}
Assert-ITExamG1SqlStateIdentity $owned $owned
foreach($field in @('instance','name','image','exe')){
 $bad=$owned|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.$field='different'
 Reject-G1Fixture ('SQL service ownership mismatch '+$field) {Assert-ITExamG1SqlStateIdentity $owned $bad}
}
$bad=$owned|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.id=1235
Reject-G1Fixture 'SQL service PID mismatch' {Assert-ITExamG1SqlStateIdentity $owned $bad}
$bad=$owned|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.ticks=201
Reject-G1Fixture 'SQL service PID reused' {Assert-ITExamG1SqlStateIdentity $owned $bad}
$bad=$owned|ConvertTo-Json -Compress|ConvertFrom-Json;$bad.state='Stopped'
Reject-G1Fixture 'SQL stopped service still has PID' {Assert-ITExamG1SqlStateIdentity $owned $bad}
$stopped=$owned|ConvertTo-Json -Compress|ConvertFrom-Json;$stopped.state='Stopped';$stopped.id=0;$stopped.ticks=0
Assert-ITExamG1SqlStateIdentity $owned $stopped
$script:ownedSqlState=$owned;$script:mockSqlState=$stopped;$script:mockSqlOldTicks=200
function Read-ITExamG1OwnedSqlState{return $script:mockSqlState}
function ReadExactOsProcess([int]$workerId){
 if($workerId -ne 1234){throw 'Unexpected mocked SQL process access.'}
 if($script:mockSqlOldTicks -eq 0){return $null}
 return [pscustomobject]@{ticks=$script:mockSqlOldTicks}
}
Reject-G1Fixture 'SQL stopped service but original process remains' {Confirm-ITExamG1OwnedSqlState}
$script:mockSqlOldTicks=201
if((Confirm-ITExamG1OwnedSqlState).state -cne 'Stopped'){throw 'Reused PID deemed original SQL process.'}
$script:mockSqlOldTicks=0
$script:sqlInstallAttempted=$false;$script:createdSql=$false
if(-not (Test-ITExamG1OwnedSqlStopped)){throw 'Unattempted SQL installation not clean.'}
$script:mockSqlService=$null;$script:mockSqlRegistration=$null
function Get-CimInstance {return $script:mockSqlService}
function Get-ItemProperty {return [pscustomobject]@{SQLEXPRESS=$script:mockSqlRegistration;LoginMode=2}}
$script:sqlInstallAttempted=$true
if(-not (Test-ITExamG1OwnedSqlStopped)){throw 'Absent unowned SQL installation not clean.'}
$script:mockSqlRegistration='unverified-instance'
if(Test-ITExamG1OwnedSqlStopped){throw 'Unverified registry instance accepted as clean.'}
$script:mockSqlRegistration=$null;$script:mockSqlService=[pscustomobject]@{Name='MSSQL$SQLEXPRESS'}
if(Test-ITExamG1OwnedSqlStopped){throw 'Unverified service accepted as stopped.'}
$script:createdSql=$true;$script:mockSqlService=$null
if(-not (Test-ITExamG1OwnedSqlStopped)){throw 'Exact stopped SQL identity not accepted.'}
$script:mockSqlState=$owned
if(Test-ITExamG1OwnedSqlStopped){throw 'Running SQL service accepted as stopped.'}
# Simulate both an initial ownership mismatch and ownership loss after initial
# proof. Mock every potential registry/SCM mutation and assert none is invoked.
$instance='MSSQL16.SQLEXPRESS';$service='MSSQL$SQLEXPRESS'
$script:cleanupCreated=$false;$script:mutationCalls=0;$script:confirmCalls=0;$script:initialProofAllowed=$false
function Confirm-ITExamG1OwnedSqlState{
 $script:confirmCalls++
 if($script:initialProofAllowed -and $script:confirmCalls -eq 1){return $owned}
 throw 'Mocked SQL ownership refusal.'
}
function Get-ITExamG1SafeSqlNumber($record){return 0}
function Mark($message){}
function Set-ItemProperty{$script:mutationCalls++;throw 'Registry mutation reached mock.'}
function Stop-Service{$script:mutationCalls++;throw 'Service stop reached mock.'}
function Start-Service{$script:mutationCalls++;throw 'Service start reached mock.'}
function Get-Service{throw 'Unexpected SCM access in refusal fixture.'}
Reject-G1Fixture 'SQL initial ownership failure' {Remove-ITExamG1OwnedSql $true}
if($script:mutationCalls -ne 0 -or $script:confirmCalls -ne 2){throw 'Initial SQL ownership failure did not block all mutation.'}
$script:initialProofAllowed=$true;$script:confirmCalls=0
Reject-G1Fixture 'SQL ownership lost before registry restore and stop' {Remove-ITExamG1OwnedSql $true}
if($script:mutationCalls -ne 0 -or $script:confirmCalls -ne 3){throw 'Late SQL ownership failure did not block all mutation.'}
$script:createdSql=$false;$script:mockSqlRegistration='unverified-instance'
Reject-G1Fixture 'SQL install attempted but not owned' {Remove-ITExamG1OwnedSql $true}
if($script:mutationCalls -ne 0){throw 'Unverified SQL install reached registry or service mutation.'}
Write-Host 'PASS offline SQL ownership registry/service image/PID/start and stop policy; initial/late identity refusal blocks all mocked mutations.'

# Canonical domain-digest policy fixtures, no SQL execution. The actual hosted
# synthetic SQL JSON zero/one/two-row fixture runs before any room-code write.
$probeTokens=$null;$probeErrors=$null
$probeAst=[System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'Invoke-CiRouteSecurityProbe.ps1'),[ref]$probeTokens,[ref]$probeErrors)
if($probeErrors.Count -ne 0){throw 'Route probe digest fixture source parse refused.'}
foreach($name in @('Assert-ITExamG1DigestRow','SameDomainDigest','Read-ITExamG1CasDiagnostics','Get-ITExamG1K6ExitCategory')){
 $matches=@($probeAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($matches.Count -ne 1){throw 'Expected one reviewed pure digest policy function.'}
 . ([scriptblock]::Create($matches[0].Extent.Text))
}
# Fixed exit enum only: no raw stderr echoed even with synthetic secret-like text.
if((Get-ITExamG1K6ExitCategory 0 $true 'dummy') -cne 'success' -or
   (Get-ITExamG1K6ExitCategory 2 $false '') -cne 'empty-stderr' -or
   (Get-ITExamG1K6ExitCategory 2 $false ('x'*65537)) -cne 'oversized-stderr' -or
   (Get-ITExamG1K6ExitCategory 2 $false "panic: synthetic-private-token`ncontext") -cne 'go-panic' -or
   (Get-ITExamG1K6ExitCategory 2 $false 'fatal error: synthetic-private-context') -cne 'go-fatal' -or
   (Get-ITExamG1K6ExitCategory 107 $false 'GoError: synthetic-private-context') -cne 'script-error' -or
   (Get-ITExamG1K6ExitCategory 2 $false 'synthetic unknown stderr') -cne 'unclassified-stderr'){throw 'Fixed child exit category mismatch.'}
Write-Host 'PASS offline fixed k6 exit categories, unknown/no/oversize stderr and no raw payload.'
$emptyHash='5ee9173b1b564e61afd2359a897c180b5ea83875a91a28537df4202aad4b3aa7'
foreach($kind in @('null','empty','empty-array')){Assert-ITExamG1DigestRow 0 $kind 0 $emptyHash}
Assert-ITExamG1DigestRow 2 'nonempty-array' 2 ('a'*64)
Reject-G1Fixture 'empty digest nonempty JSON' {Assert-ITExamG1DigestRow 0 'nonempty-array' 0 $emptyHash}
Reject-G1Fixture 'empty digest wrong canonical hash' {Assert-ITExamG1DigestRow 0 'null' 0 ('b'*64)}
Reject-G1Fixture 'nonempty digest empty JSON' {Assert-ITExamG1DigestRow 1 'null' 1 ('a'*64)}
Reject-G1Fixture 'digest serialized row count differs' {Assert-ITExamG1DigestRow 2 'nonempty-array' 1 ('a'*64)}
Reject-G1Fixture 'digest invalid JSON shape' {Assert-ITExamG1DigestRow 1 'invalid' 1 ('a'*64)}
Reject-G1Fixture 'digest missing hex' {Assert-ITExamG1DigestRow 0 'empty-array' 0 ''}
$left=[pscustomobject]@{digest=('a'*64);queryCount=2;counts=[ordered]@{Exam=1;ExamAttempts=0}}
$right=[pscustomobject]@{digest=('a'*64);queryCount=2;counts=[ordered]@{Exam=1;ExamAttempts=0}}
if(-not (SameDomainDigest $left $right)){throw 'Equal digest/count fixture rejected.'}
$right.counts.ExamAttempts=1
if(SameDomainDigest $left $right){throw 'Different scoped row count accepted.'}
Write-Host 'PASS offline canonical zero-row digest, nonempty shape/count refusals and exact before/after count comparison.'
# CAS diagnostic records are fixed enums/numbers only; never echo unknown
# strings, payloads or private stderr. Fixtures use only synthetic markers.
$diagFile=Join-Path $PSScriptRoot 'cas-diagnostic-fixture.txt'
if(Test-Path -LiteralPath $diagFile){throw 'Diagnostic fixture file must be fresh.'}
try{
 [IO.File]::WriteAllLines($diagFile,@(
  'ITEXAM_CAS_STEP {"phase":"prepare","step":"protected-exam-start","status":302}',
  'ITEXAM_CAS_CHECK {"phase":"prepare","check":"protected POST clean redirect","passed":true}',
  'ITEXAM_ACK {"prefix":"lt_demo","username":"lt_demo_s001","examId":1,"attemptId":"1","questionId":"1","revision":"1","selectedId":"A"}'
 ),[Text.Encoding]::UTF8)
 if(-not (Read-ITExamG1CasDiagnostics $diagFile 'cas-prepare' 0 $true)){throw 'Known CAS diagnostics refused.'}
 [IO.File]::WriteAllLines($diagFile,@(
  'ITEXAM_CAS_STEP {"phase":"prepare","step":"save","status":400}',
  'ITEXAM_CAS_CHECK {"phase":"prepare","check":"JSON transport","passed":false}'
 ),[Text.Encoding]::UTF8)
 if(Read-ITExamG1CasDiagnostics $diagFile 'cas-prepare' 1 $true){throw 'Failed CAS check accepted.'}
 [IO.File]::WriteAllLines($diagFile,@('ITEXAM_CAS_STEP {"phase":"prepare","step":"unapproved-sensitive-fixture-marker","status":200}'),[Text.Encoding]::UTF8)
 if(Read-ITExamG1CasDiagnostics $diagFile 'cas-prepare' 1 $false){throw 'Unapproved diagnostic label accepted.'}
 [IO.File]::WriteAllLines($diagFile,@('ITEXAM_CAS_STEP {"phase":"prepare","step":"save","status":200,"body":"synthetic-refused-field"}'),[Text.Encoding]::UTF8)
 if(Read-ITExamG1CasDiagnostics $diagFile 'cas-prepare' 1 $false){throw 'Unexpected diagnostic payload field accepted.'}
}finally{[IO.File]::Delete($diagFile)}
Write-Host 'PASS offline fixed CAS diagnostic labels/statuses, failure and unexpected payload refusal.'
# Offline private removal policy/mocks only: no actual filesystem deletion,
# registry/SCM operations or process killing.
foreach($name in @('Get-ITExamG1PrivateCategory','Test-ITExamG1PrivateTransientCode','Get-ITExamG1PrivateIoCode','Assert-ITExamG1PrivateTree','Remove-ITExamG1PrivateTarget')){
 $matches=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 if($matches.Count -ne 1){throw 'Expected exact private cleanup fixture function.'}
 . ([scriptblock]::Create($matches[0].Extent.Text))
}
if((Get-ITExamG1PrivateCategory 'site') -cne 'site' -or (Get-ITExamG1PrivateCategory 'downloads') -cne 'downloads' -or
   (Get-ITExamG1PrivateCategory ('route-probe-private-'+('a'*32))) -cne 'probe-private' -or (Get-ITExamG1PrivateCategory 'lab.cer') -cne 'certificate-file' -or
   (Get-ITExamG1PrivateCategory 'report') -cne 'unexpected' -or (Get-ITExamG1PrivateCategory 'unowned') -cne 'unexpected'){throw 'Private cleanup whitelist mismatch.'}
foreach($code in @(32,33,145)){if(-not (Test-ITExamG1PrivateTransientCode $code)){throw 'Transient retry code missing.'}}
foreach($code in @(0,3,5,87,267)){if(Test-ITExamG1PrivateTransientCode $code){throw 'Unsafe retry code accepted.'}}
Reject-G1Fixture 'private tree outside owned parent' {Assert-ITExamG1PrivateTree 'C:\unowned\file' 'C:\owned-lab'}
$script:privateDeleteCalls=0;$script:privateConfirmCalls=0;$script:privateExists=$true;$script:privateFaultCode=32
function Confirm-ITExamG1PrivateRemovalShutdown([bool]$iisGone,[bool]$sqlStopped){
 Assert-ITExamG1CleanupRelease $iisGone $sqlStopped
 $script:privateConfirmCalls++
}
function Assert-ITExamG1PrivateTree([string]$path,[string]$ownedParent){}
function Get-ITExamG1PrivateItemOrNull([string]$path){if($script:privateExists){return [pscustomobject]@{Name='synthetic-owned'}}return $null}
function Remove-Item{
 $script:privateDeleteCalls++
 if($script:privateFaultCode -eq 32 -and $script:privateDeleteCalls -ge 3){$script:privateExists=$false;return}
 $hresult=if($script:privateFaultCode -eq 32){-2147024864}else{-2147024891}
 throw [IO.IOException]::new('Synthetic private removal fixture',$hresult)
}
function Start-Sleep{}
Remove-ITExamG1PrivateTarget 'C:\owned-lab\site' 'C:\owned-lab' 'site' $true $true
if($script:privateDeleteCalls -ne 3 -or $script:privateConfirmCalls -ne 3 -or $script:privateExists){throw 'Bounded transient retry fixture failed.'}
$script:privateFaultCode=5;$script:privateDeleteCalls=0;$script:privateConfirmCalls=0;$script:privateExists=$true
Reject-G1Fixture 'private permanent access failure' {Remove-ITExamG1PrivateTarget 'C:\owned-lab\site' 'C:\owned-lab' 'site' $true $true}
if($script:privateDeleteCalls -ne 1 -or $script:privateConfirmCalls -ne 1){throw 'Permanent private failure retried.'}
$script:privateDeleteCalls=0;$script:privateConfirmCalls=0
Reject-G1Fixture 'private removal wrong category/path' {Remove-ITExamG1PrivateTarget 'C:\owned-lab\other' 'C:\owned-lab' 'site' $true $true}
Reject-G1Fixture 'private removal missing shutdown' {Remove-ITExamG1PrivateTarget 'C:\owned-lab\site' 'C:\owned-lab' 'site' $false $true}
if($script:privateDeleteCalls -ne 0){throw 'Missing shutdown reached private deletion.'}
Write-Host 'PASS offline private path whitelist/boundary and bounded transient-only retry with mandatory shutdown recheck; no actual deletion.'

# Synthetic secret-leaf deletion mock: no actual ACL or filesystem changes.
$leafFn=@($labAst.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Remove-ITExamG1PrivateSecretLeaf'},$true))
if($leafFn.Count -ne 1 -or $leafFn[0].Extent.Text -match '(?i)Set-Acl|icacls|takeown|Stop-Process|taskkill|\.Kill\(|Get-Content|ReadAllText|ReadAllBytes'){throw 'Secret leaf cleaner may not modify ACLs, kill processes or read secret contents.'}
. ([scriptblock]::Create($leafFn[0].Extent.Text))
$site='C:\owned-lab\site'
$script:privateSecretLeafExpected=$true;$script:privateSecretLeafRemoved=$false
$script:privateConfig='C:\owned-lab\site\App_Data\ITExamConfig\connectionStrings.config'
$script:ownedFixtureDbRemoved=$true;$script:ownedTwoScopedLoginsRemoved=$true;$script:cleanupPrincipalDisabled=$true;$script:cleanupPrincipalDropped=$false;$script:sqlWindowsOnlyRestored=$true
$script:leafExists=$true;$script:leafDenied=$false;$script:leafDeleteCalls=0
function Get-ITExamG1PrivateItemOrNull([string]$path){
 $full=[IO.Path]::GetFullPath($path)
 if($full -iin @($site,(Join-Path $site 'App_Data'),(Join-Path $site 'App_Data\ITExamConfig'))){
  return [pscustomobject]@{FullName=$full;PSIsContainer=$true;Attributes=[IO.FileAttributes]::Directory}
 }
 if($full -ieq 'C:\owned-lab\site\App_Data\ITExamConfig\connectionStrings.config'){
  if($script:leafExists){return [pscustomobject]@{FullName=$full;PSIsContainer=$false;Attributes=[IO.FileAttributes]::Normal}}
  return $null
 }
 throw 'Unexpected path in synthetic secret-leaf fixture.'
}
function Remove-Item([string]$LiteralPath,[switch]$Force,[switch]$Recurse,[string]$ErrorAction){
 $script:leafDeleteCalls++
 if($LiteralPath -ine 'C:\owned-lab\site\App_Data\ITExamConfig\connectionStrings.config' -or $Recurse){throw 'Synthetic secret leaf deletion path/scope mismatch.'}
 if($script:leafDenied){throw [UnauthorizedAccessException]::new('Synthetic leaf access denied.')}
 $script:leafExists=$false
}
Remove-ITExamG1PrivateSecretLeaf $true $true
if(-not $script:privateSecretLeafRemoved -or $script:leafExists -or $script:leafDeleteCalls -ne 1){throw 'Exact synthetic secret leaf deletion fixture failed.'}
$script:leafExists=$true;$script:leafDenied=$true;$script:privateSecretLeafRemoved=$false;$script:leafDeleteCalls=0
Reject-G1Fixture 'secret leaf existing ACL denied' {Remove-ITExamG1PrivateSecretLeaf $true $true}
if($script:privateSecretLeafRemoved -or -not $script:leafExists -or $script:leafDeleteCalls -ne 1){throw 'Denied secret leaf cleanup was retried or falsely claimed.'}
$script:privateConfig='C:\unowned\connectionStrings.config';$script:leafDeleteCalls=0
Reject-G1Fixture 'secret leaf wrong exact path' {Remove-ITExamG1PrivateSecretLeaf $true $true}
if($script:leafDeleteCalls -ne 0){throw 'Unexpected secret leaf path reached mutation.'}
$script:privateConfig='C:\owned-lab\site\App_Data\ITExamConfig\connectionStrings.config';$script:ownedTwoScopedLoginsRemoved=$false
Reject-G1Fixture 'secret leaf teardown proof missing' {Remove-ITExamG1PrivateSecretLeaf $true $true}
if($script:leafDeleteCalls -ne 0){throw 'Missing SQL teardown proof reached secret leaf mutation.'}
Write-Host 'PASS offline exact secret-leaf absence, denied ACL no retry, wrong path and missing teardown refusal; no actual deletion.'
