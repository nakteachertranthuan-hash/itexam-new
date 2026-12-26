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
