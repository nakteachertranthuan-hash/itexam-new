# Exact integrated CI lab-only overlay producer, no deployment or root/server config.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ApprovedSourceSha,
      [Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'G1RouteLabPins.ps1')
Assert-ITExamG1Condition ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and
 $env:RUNNER_OS -ceq 'Windows' -and $env:GITHUB_REPOSITORY -ceq 'nakteachertranthuan-hash/itexam-new' -and
 $env:GITHUB_REF -ceq 'refs/heads/refactor/technical-audit-next-integrated' -and $env:GITHUB_EVENT_NAME -ceq 'push') 'Exact integrated hosted artifact producer only.'
Assert-ITExamG1Hex $ApprovedSourceSha 40
Assert-ITExamG1Condition ($ApprovedSourceSha -ceq $env:GITHUB_SHA) 'Reviewed source SHA mismatch.'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Assert-ITExamG1Condition ((& git -C $repo rev-parse HEAD).Trim() -ceq $ApprovedSourceSha -and $LASTEXITCODE -eq 0) 'Checkout mismatch.'
& git -C $repo diff --quiet HEAD --
Assert-ITExamG1Condition ($LASTEXITCODE -eq 0) 'Tracked source changed during CI.'
[xml]$tests=Get-Content -LiteralPath (Join-Path $repo 'TestResult.xml') -Raw
$r=$tests.SelectSingleNode('/test-run')
Assert-ITExamG1Condition ($r -and $r.result -ceq 'Passed' -and [long]$r.total -ge 1036 -and $r.total -eq $r.passed -and
 [long]$r.failed -eq 0 -and [long]$r.skipped -eq 0 -and [long]$r.inconclusive -eq 0 -and [long]$r.warnings -eq 0) 'Entire exact integrated test run must pass before packaging.'
$out=[IO.Path]::GetFullPath($OutputDirectory)
$temp=[IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\')+'\'
Assert-ITExamG1Condition ($out.StartsWith($temp,[StringComparison]::OrdinalIgnoreCase) -and -not (Test-Path -LiteralPath $out)) 'Fresh RUNNER_TEMP output required.'
$overlay=Join-Path $out 'site-overlay';New-Item -ItemType Directory -Path $out,$overlay -Force|Out-Null
try{
 $records=New-Object Collections.Generic.List[object]
 $seen=@{}
 function Add-ITExamG1Overlay([string]$relative){
  $canonical=$relative.Replace('\','/')
  $recordPath='site-overlay/'+$canonical
  Assert-ITExamG1OverlayPath $recordPath
  Assert-ITExamG1Condition (-not $seen.ContainsKey($recordPath)) 'Duplicate runtime content file.'
  $seen[$recordPath]=$true
  $source=Join-Path $repo $relative
  $item=Get-Item -LiteralPath $source
  Assert-ITExamG1Condition (-not $item.PSIsContainer -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
   $item.Length -gt 0 -and $item.Length -le 16777216) 'Unsafe built runtime file.'
  $target=Join-Path $overlay $relative
  New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force|Out-Null
  Copy-Item -LiteralPath $source -Destination $target
  $hash=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
  Assert-ITExamG1Condition ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $hash) 'Copied runtime mismatch.'
  $records.Add([pscustomobject]@{path=$recordPath;bytes=[long]$item.Length;sha256=$hash})
 }
 [xml]$project=Get-Content -LiteralPath (Join-Path $repo 'itexam-v2.csproj') -Raw
 foreach($node in $project.SelectNodes("//*[local-name()='Content'][@Include]")){
  $rel=[string]$node.Include
  if(($rel -match '^(Views|Content|Scripts)\\' -or $rel -in @('Global.asax','favicon.ico')) -and $rel -notmatch '(?i)(^|\\)Web\.config$'){
   Add-ITExamG1Overlay $rel
  }
 }
 $bin=Join-Path $repo 'bin'
 Assert-ITExamG1Condition (@(Get-ChildItem -LiteralPath $bin -Recurse -Force|Where-Object{$_.Attributes -band [IO.FileAttributes]::ReparsePoint}).Count -eq 0) 'Reparse link in built runtime.'
 foreach($file in @(Get-ChildItem -LiteralPath $bin -Recurse -File -Force)){
  if($file.Extension -in @('.dll','.exe','.config','.rsp')){Add-ITExamG1Overlay ($file.FullName.Substring($repo.Length+1))}
 }
 foreach($required in @('site-overlay/bin/itexam-v2.dll','site-overlay/bin/EntityFramework.dll','site-overlay/bin/EntityFramework.SqlServer.dll',
  'site-overlay/bin/roslyn/csc.exe','site-overlay/Global.asax','site-overlay/Views/Exam/TakeExam.cshtml','site-overlay/Views/Account/Login.cshtml')){
  Assert-ITExamG1Condition ($seen.ContainsKey($required)) 'Essential exact runtime file missing.'
 }
 $manifest=[ordered]@{source_commit=$ApprovedSourceSha;source_tree_verified_baseline=$ApprovedSourceSha;
  run_id=$env:GITHUB_RUN_ID;run_attempt=$env:GITHUB_RUN_ATTEMPT;overlay_file_count=$records.Count;
  files=@($records|Sort-Object path)}
 $manifest|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $out 'manifest.json') -Encoding UTF8
 Write-Host ('PASS lab-only exact runtime overlay files='+$records.Count+'; no server/private configuration or deployment.')
}catch{if(Test-Path -LiteralPath $out){Remove-Item -LiteralPath $out -Recurse -Force};throw 'G1 runtime packaging refused.'}
