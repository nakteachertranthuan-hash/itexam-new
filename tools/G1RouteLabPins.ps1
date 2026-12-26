# Shared pure validation for the exact G1+ offline lab lock. Dot-source only.
# No network, no SQL, no execution or filesystem writes in these functions.
function Assert-ITExamG1Condition($ok,[string]$message){if(-not $ok){throw $message}}
function Get-ITExamG1Sha256([byte[]]$bytes){
 $sha=[Security.Cryptography.SHA256]::Create()
 try{return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').ToLowerInvariant()}
 finally{$sha.Dispose()}
}
function Assert-ITExamG1Hex([string]$value,[int]$length){
 Assert-ITExamG1Condition ($value.Length -eq $length -and $value -cmatch '^[0-9a-f]+$') 'Invalid exact hash.'
}
function Assert-ITExamG1IdList($ids){
 $items=@($ids)
 $immutablePrefix=@(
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
 Assert-ITExamG1Condition ($items.Count -ge 43 -and $items.Count -le 128 -and
    @($items|Sort-Object -Unique).Count -eq $items.Count -and
    @($items|Where-Object{$_ -cnotmatch '^[0-9]{15}_[A-Za-z0-9_]+$'}).Count -eq 0 -and
    $items[0] -ceq '202611130411486_InitialItExamV2Schema' -and
    $items[41] -ceq '202612250000000_AddExamResultPolicyAndAnswerRevision' -and
    $items -ccontains '202612260815000_AddLocalLoginThrottle') 'Missing or malformed exact G1+ migrations.'
 for($i=0;$i -lt $immutablePrefix.Count;$i++){
  Assert-ITExamG1Condition ([string]$items[$i] -ceq $immutablePrefix[$i]) 'Historical 42 plus shared G1 migration prefix changed.'
 }
 for($i=1;$i -lt $items.Count;$i++){
  Assert-ITExamG1Condition ([string]::CompareOrdinal([string]$items[$i-1],[string]$items[$i]) -lt 0) 'Migration IDs must be exact ordinal order.'
 }
}
function Assert-ITExamG1SameIds($actual,$expected){
 Assert-ITExamG1IdList $expected
 $a=@($actual);$b=@($expected)
 Assert-ITExamG1Condition ($a.Count -eq $b.Count) 'Migration count mismatch.'
 for($i=0;$i -lt $b.Count;$i++){
  Assert-ITExamG1Condition ([string]$a[$i] -ceq [string]$b[$i]) 'Exact migration identity/order mismatch.'
 }
}
function Assert-ITExamG1ArchivePath([string]$path){
 Assert-ITExamG1Condition ($path.Length -ge 1 -and $path.Length -le 160 -and
    $path -cmatch '^[A-Za-z0-9_. /()@+\-]+$' -and
    $path -notmatch '(^/|(^|/)(\.|\.\.)(/|$)|//|[ .](/|$)|(^|/)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|/|$))') 'Unsafe archive path.'
}
function Assert-ITExamG1UniquePaths($paths){
 $items=@($paths)
 foreach($path in $items){Assert-ITExamG1ArchivePath ([string]$path)}
 Assert-ITExamG1Condition (@($items|Sort-Object -Unique).Count -eq $items.Count) 'Archive path collision.'
}
function Assert-ITExamG1ZipEntryShape($entry,[long]$exactBytes){
 Assert-ITExamG1Condition ($entry -and $exactBytes -gt 0 -and $exactBytes -le 104857600 -and $entry.Length -eq $exactBytes -and
    (([long]$entry.ExternalAttributes -shr 16) -band 0xF000) -ne 0xA000 -and
    (([long]$entry.ExternalAttributes) -band 0x400) -eq 0) 'Archive entry size/link mismatch.'
}
function Assert-ITExamG1OverlayPath([string]$path){
 Assert-ITExamG1ArchivePath $path
 Assert-ITExamG1Condition ($path -cmatch '^site-overlay/(?:(?:bin|Views|Content|Scripts)/.+|Global\.asax|favicon\.ico)$' -and
    $path -notmatch '(?i)(^|/)(App_Data|AppSettings[^/]*\.config|connectionStrings\.config|machineKey\.config|Web\.config|key[^/]*SA[^/]*\.json|SA\.json)(/|$)|\.(pfx|p12|pem|key|bak|mdf|ldf)$') 'Unapproved/private overlay path.'
}
function Assert-ITExamG1PropertySet($object,[string[]]$names){
 Assert-ITExamG1Condition ($null -ne $object -and @($object.PSObject.Properties.Name).Count -eq $names.Count -and
    @($object.PSObject.Properties.Name|Where-Object{$_ -cnotin $names}).Count -eq 0) 'Lock or manifest property set mismatch.'
}
function Assert-ITExamG1ArtifactPin($p,[string]$expectedName,[long]$maxZip,[long]$maxManifest){
 Assert-ITExamG1Condition ([long]$p.id -gt 0 -and $p.name -ceq $expectedName -and [long]$p.zip_bytes -gt 0 -and
    [long]$p.zip_bytes -le $maxZip -and [long]$p.manifest_bytes -gt 0 -and [long]$p.manifest_bytes -le $maxManifest) 'Invalid pinned artifact metadata.'
 Assert-ITExamG1Hex ([string]$p.zip_sha256) 64
 Assert-ITExamG1Hex ([string]$p.manifest_sha256) 64
}
function Assert-ITExamG1LockShape($lock){
 Assert-ITExamG1PropertySet $lock @('version','approved','repository','repository_id','lab_ref','candidate','runtime','schema','supplements','k6_exe_sha256')
 Assert-ITExamG1Condition ($lock.version -eq 1 -and $lock.approved -is [bool] -and $lock.approved -eq $true -and
    $lock.repository -ceq 'nakteachertranthuan-hash/itexam-new' -and [long]$lock.repository_id -eq 1471092931 -and
    $lock.lab_ref -ceq 'refs/heads/refactor/technical-audit-g1-route-lab') 'No approved exact G1 lab lock.'
 $c=$lock.candidate
 Assert-ITExamG1PropertySet $c @('source_commit','source_tree','head_branch','run_id','run_attempt','test_count','test_passed','nunit')
 Assert-ITExamG1Hex ([string]$c.source_commit) 40
 Assert-ITExamG1Hex ([string]$c.source_tree) 40
 Assert-ITExamG1Condition ($c.head_branch -ceq 'refactor/technical-audit-next-integrated' -and [long]$c.run_id -gt 0 -and
    [long]$c.run_attempt -gt 0 -and [long]$c.test_count -ge 1036 -and [long]$c.test_passed -eq [long]$c.test_count) 'Candidate CI source or test gate not pinned.'
 $n=$c.nunit
 Assert-ITExamG1PropertySet $n @('id','name','zip_sha256','zip_bytes','xml_sha256','xml_bytes')
 Assert-ITExamG1Condition ([long]$n.id -gt 0 -and $n.name -ceq 'itexam-next-integrated-nunit-results' -and
    [long]$n.zip_bytes -gt 0 -and [long]$n.zip_bytes -le 20971520 -and [long]$n.xml_bytes -gt 0 -and
    [long]$n.xml_bytes -le 33554432) 'Invalid exact NUnit evidence pin.'
 Assert-ITExamG1Hex ([string]$n.zip_sha256) 64
 Assert-ITExamG1Hex ([string]$n.xml_sha256) 64
 $r=$lock.runtime
 Assert-ITExamG1PropertySet $r @('id','name','zip_sha256','zip_bytes','manifest_sha256','manifest_bytes','dll_sha256','dll_bytes','files_count','overlay_count','total_bytes','review_paths')
 Assert-ITExamG1ArtifactPin $r 'itexam-qa-overlay-g1' 104857600 1048576
 Assert-ITExamG1Hex ([string]$r.dll_sha256) 64
 Assert-ITExamG1Condition ([long]$r.dll_bytes -gt 0 -and [long]$r.dll_bytes -le 16777216 -and
    [int]$r.files_count -ge 1 -and [int]$r.files_count -le 1000 -and [int]$r.overlay_count -ge 1 -and
    [int]$r.files_count -eq ([int]$r.overlay_count+@($r.review_paths).Count) -and
    @($r.review_paths|Sort-Object -Unique).Count -eq @($r.review_paths).Count -and
    [long]$r.total_bytes -gt 0 -and [long]$r.total_bytes -le 209715200) 'Invalid runtime file-count/byte pins.'
 foreach($path in @($r.review_paths)){Assert-ITExamG1ArchivePath ([string]$path);Assert-ITExamG1Condition ($path -clike 'review-only/*') 'Invalid exact review-only path.'}
 $s=$lock.schema
 Assert-ITExamG1PropertySet $s @('id','name','zip_sha256','zip_bytes','manifest_sha256','manifest_bytes','sql_sha256','sql_bytes','ids_sha256','ids_bytes','migration_ids','generator_sha256','generator_blob_sha')
 Assert-ITExamG1ArtifactPin $s 'itexam-g1-static-schema' 10485760 524288
 Assert-ITExamG1Hex ([string]$s.sql_sha256) 64
 Assert-ITExamG1Hex ([string]$s.ids_sha256) 64
 Assert-ITExamG1Hex ([string]$s.generator_sha256) 64
 Assert-ITExamG1Hex ([string]$s.generator_blob_sha) 40
 Assert-ITExamG1Condition ([long]$s.sql_bytes -gt 0 -and [long]$s.sql_bytes -le 8388608 -and [long]$s.ids_bytes -gt 0 -and [long]$s.ids_bytes -le 32768 -and $s.id -ne $r.id -and $s.id -ne $n.id -and $r.id -ne $n.id) 'Invalid schema file pins.'
 Assert-ITExamG1IdList $s.migration_ids
 $supp=@($lock.supplements)
 $paths=@('Web.config','Views/Web.config','Resources/logo.png')
 Assert-ITExamG1Condition ($supp.Count -eq 3 -and @($supp.path|Sort-Object -Unique).Count -eq 3 -and @($supp|Where-Object{$_.path -cnotin $paths}).Count -eq 0) 'Exact supplementary source paths mismatch.'
 foreach($entry in $supp){
  Assert-ITExamG1PropertySet $entry @('path','git_blob_sha','sha256','bytes')
  Assert-ITExamG1Hex ([string]$entry.git_blob_sha) 40
  Assert-ITExamG1Hex ([string]$entry.sha256) 64
  Assert-ITExamG1Condition ([long]$entry.bytes -gt 0 -and [long]$entry.bytes -le 4194304) 'Invalid supplementary byte pin.'
 }
 Assert-ITExamG1Hex ([string]$lock.k6_exe_sha256) 64
}
function Assert-ITExamG1SqlSafety([string]$sql,$ids){
 Assert-ITExamG1IdList $ids
 Assert-ITExamG1Condition (-not [string]::IsNullOrWhiteSpace($sql) -and @($ids|Where-Object{-not $sql.Contains([string]$_)}).Count -eq 0) 'Static SQL does not contain all pinned IDs.'
 Assert-ITExamG1Condition ($sql -notmatch '(?im)^\s*(USE\s+|(?:CREATE|DROP|ALTER)\s+(?:DATABASE|LOGIN|USER|ROLE|CREDENTIAL|SERVER ROLE|ENDPOINT)\b|BACKUP\s+|RESTORE\s+|GRANT\s+|DENY\s+|REVOKE\s+|:|!|GO\s+[0-9]+)|xp_cmdshell|sp_execute_external_script|OPENROWSET\s*\(|OPENQUERY\s*\(|sp_addlinkedserver|sp_configure|sp_addrolemember|nhtuymh5_|itexam\.online|file://|[A-Za-z]:\\') 'Unsafe static schema SQL.'
 Assert-ITExamG1Condition ($sql -notmatch '(?i)\b(STRING_AGG|TRANSLATE|CONCAT_WS|TRIM)\s*\(|CREATE\s+OR\s+ALTER') 'SQL Server 2016 compatibility review required.'
}
function Assert-ITExamG1HostedRun([string]$repo){
 Assert-ITExamG1Condition ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and
  $env:LAB_RUNNER_ENV -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows' -and
  $env:GITHUB_REPOSITORY -ceq 'nakteachertranthuan-hash/itexam-new' -and
  $env:GITHUB_REF -ceq 'refs/heads/refactor/technical-audit-g1-route-lab' -and $env:GITHUB_EVENT_NAME -ceq 'push') 'Only exact disposable hosted G1 route lab ref.'
 Assert-ITExamG1Hex $env:GITHUB_SHA 40
 $head=(& git -C $repo rev-parse HEAD).Trim()
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and $head -ceq $env:GITHUB_SHA) 'Lab checkout SHA mismatch.'
}
function Read-ITExamG1ApprovedLock([string]$repo,[string]$approvedLockSha256){
 Assert-ITExamG1HostedRun $repo
 Assert-ITExamG1Hex $approvedLockSha256 64
 $path=Join-Path $repo 'tools\g1-route-lab-candidate.lock.json'
 Assert-ITExamG1Condition ((Test-Path -LiteralPath $path -PathType Leaf) -and (Get-Item -LiteralPath $path).Length -le 131072) 'Approved lock absent or oversized.'
 [byte[]]$bytes=[IO.File]::ReadAllBytes($path)
 Assert-ITExamG1Condition ((Get-ITExamG1Sha256 $bytes) -ceq $approvedLockSha256) 'Externally reviewed lock SHA mismatch.'
 $lock=([Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF))|ConvertFrom-Json
 Assert-ITExamG1LockShape $lock
 return $lock
}
