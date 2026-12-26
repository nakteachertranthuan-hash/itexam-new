# Exact integrated CI static SQL packaging. Only called after approved runtime overlay from this same build.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ApprovedSourceSha,
 [Parameter(Mandatory=$true)][string]$ApprovedDllSha256,
 [Parameter(Mandatory=$true)][string]$ApprovedGeneratorSha256,
 [Parameter(Mandatory=$true)][string]$ReviewedIdsPath,
 [Parameter(Mandatory=$true)][string]$ReviewedIdsSha256,
 [Parameter(Mandatory=$true)][string]$RuntimeOverlayDirectory,
 [Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'G1RouteLabPins.ps1')
Assert-ITExamG1Condition ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and
 $env:RUNNER_OS -ceq 'Windows' -and $env:GITHUB_REPOSITORY -ceq 'nakteachertranthuan-hash/itexam-new' -and
 $env:GITHUB_REF -ceq 'refs/heads/refactor/technical-audit-next-integrated' -and $env:GITHUB_EVENT_NAME -ceq 'push') 'Exact integrated hosted schema producer only.'
Assert-ITExamG1Hex $ApprovedSourceSha 40
foreach($hash in @($ApprovedDllSha256,$ApprovedGeneratorSha256,$ReviewedIdsSha256)){Assert-ITExamG1Hex $hash 64}
Assert-ITExamG1Condition ($ApprovedSourceSha -ceq $env:GITHUB_SHA) 'Reviewed candidate SHA mismatch.'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Assert-ITExamG1Condition ((& git -C $repo rev-parse HEAD).Trim() -ceq $ApprovedSourceSha -and $LASTEXITCODE -eq 0) 'Candidate checkout SHA mismatch.'
& git -C $repo diff --quiet HEAD --
Assert-ITExamG1Condition ($LASTEXITCODE -eq 0) 'Tracked source changed during CI.'
function FileHash([string]$file){return (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()}
$generator=Join-Path $PSScriptRoot 'G1RouteSchemaScripts.cs'
$generatorBlob=(& git -C $repo rev-parse ($ApprovedSourceSha+':tools/G1RouteSchemaScripts.cs')).Trim()
Assert-ITExamG1Condition ($LASTEXITCODE -eq 0) 'Generator not tracked in exact candidate source.'
Assert-ITExamG1Hex $generatorBlob 40
$reviewedFullPath=[IO.Path]::GetFullPath($ReviewedIdsPath)
Assert-ITExamG1Condition ($reviewedFullPath.StartsWith($repo.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -or
 $reviewedFullPath.StartsWith([IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) 'Reviewed IDs file outside owned source/temp.'
Assert-ITExamG1Condition ((FileHash $generator) -ceq $ApprovedGeneratorSha256 -and (FileHash $ReviewedIdsPath) -ceq $ReviewedIdsSha256) 'Reviewed generator/ID file SHA mismatch.'
# Windows PowerShell 5 Get-Content strings carry provider ETS note properties.
# ReadAllLines returns plain CLR strings, not provider-wrapped output objects.
[string[]]$expected=[IO.File]::ReadAllLines($ReviewedIdsPath,[Text.Encoding]::UTF8)
Assert-ITExamG1IdList $expected
$paths=@(& git -C $repo ls-tree -r --name-only $ApprovedSourceSha -- Migrations)
Assert-ITExamG1Condition ($LASTEXITCODE -eq 0) 'Candidate migration source listing failed.'
$sourceIds=@($paths|ForEach-Object{if($_ -cmatch '^Migrations/([0-9]{15}_[A-Za-z0-9_]+)\.Designer\.cs$'){$Matches[1]}}|Sort-Object)
Assert-ITExamG1SameIds $sourceIds $expected
$temp=[IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\')+'\'
$out=[IO.Path]::GetFullPath($OutputDirectory)
$runtime=[IO.Path]::GetFullPath($RuntimeOverlayDirectory)
Assert-ITExamG1Condition ($out.StartsWith($temp,[StringComparison]::OrdinalIgnoreCase) -and -not (Test-Path -LiteralPath $out) -and
 $runtime.StartsWith($temp,[StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $runtime)) 'Fresh CI output or runtime location refused.'
$runtimeManifest=Get-Content -LiteralPath (Join-Path $runtime 'manifest.json') -Raw | ConvertFrom-Json
$dll=@($runtimeManifest.files|Where-Object{$_.path -ceq 'site-overlay/bin/itexam-v2.dll'})
Assert-ITExamG1Condition ($runtimeManifest.source_commit -ceq $ApprovedSourceSha -and $runtimeManifest.source_tree_verified_baseline -ceq $ApprovedSourceSha -and
 [string]$runtimeManifest.run_id -ceq $env:GITHUB_RUN_ID -and [string]$runtimeManifest.run_attempt -ceq $env:GITHUB_RUN_ATTEMPT -and
 $dll.Count -eq 1 -and $dll[0].sha256 -ceq $ApprovedDllSha256 -and
 (FileHash (Join-Path $runtime 'site-overlay\bin\itexam-v2.dll')) -ceq $ApprovedDllSha256 -and
 (FileHash (Join-Path $repo 'bin\itexam-v2.dll')) -ceq $ApprovedDllSha256) 'Schema DLL must match exact same runtime overlay assembly.'
$work=Join-Path $env:RUNNER_TEMP ('g1-schema-generator-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work|Out-Null
try{
 Copy-Item -Path (Join-Path $runtime 'site-overlay\bin\*') -Destination $work -Recurse
 $idsCopy=Join-Path $work 'reviewed-ids.txt'
 Copy-Item -LiteralPath $ReviewedIdsPath -Destination $idsCopy
 $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
 $exe=Join-Path $work 'G1RouteSchemaScripts.exe'
 & $csc /nologo /target:exe /optimize+ ('/out:'+$exe) /reference:System.Data.dll ('/reference:'+(Join-Path $work 'EntityFramework.dll')) $generator
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $exe)) 'Static generator compilation failed.'
 Copy-Item -LiteralPath (Join-Path $repo 'itexam-v2.Tests\bin\Release\itexam-v2.Tests.exe.config') -Destination ($exe+'.config')
 & $exe $ApprovedSourceSha $ApprovedDllSha256 $idsCopy $ReviewedIdsSha256 $out
 Assert-ITExamG1Condition ($LASTEXITCODE -eq 0) 'Exact DLL schema generation failed.'
 $sql=Join-Path $out 'full-schema-REVIEW-ONLY.sql';$ids=Join-Path $out 'migration-ids.txt'
 Assert-ITExamG1SameIds @(Get-Content -LiteralPath $ids -Encoding UTF8) $expected
 Assert-ITExamG1SqlSafety (Get-Content -LiteralPath $sql -Raw -Encoding UTF8) $expected
 $records=@(foreach($name in @('full-schema-REVIEW-ONLY.sql','migration-ids.txt')){
  $file=Join-Path $out $name
  [ordered]@{path=$name;bytes=(Get-Item -LiteralPath $file).Length;sha256=(FileHash $file)}
 })
 $manifest=[ordered]@{source_commit=$ApprovedSourceSha;source_tree_verified_baseline=$ApprovedSourceSha;source_dll_sha256=$ApprovedDllSha256;
  generator_sha256=$ApprovedGeneratorSha256;generator_blob_sha=$generatorBlob;run_id=$env:GITHUB_RUN_ID;run_attempt=$env:GITHUB_RUN_ATTEMPT;
  migration_ids=$expected;files=$records
 }
 $json=$manifest|ConvertTo-Json -Depth 6
 [byte[]]$manifestBytes=[Text.Encoding]::UTF8.GetBytes($json)
 Assert-ITExamG1Condition ($manifestBytes.Length -gt 0 -and $manifestBytes.Length -le 524288) 'Schema manifest exceeds exact 512 KiB bound.'
 $roundTrip=$json|ConvertFrom-Json
 Assert-ITExamG1PropertySet $roundTrip @('source_commit','source_tree_verified_baseline','source_dll_sha256','generator_sha256','generator_blob_sha','run_id','run_attempt','migration_ids','files')
 Assert-ITExamG1Condition (@($roundTrip.migration_ids|Where-Object{$_ -isnot [string]}).Count -eq 0) 'Schema manifest migration IDs must be plain JSON strings.'
 Assert-ITExamG1SameIds $roundTrip.migration_ids $expected
 Assert-ITExamG1Condition (
  $records.Count -eq 2 -and @($roundTrip.files).Count -eq 2 -and
  (Get-Item -LiteralPath $sql).Length -le 8388608 -and (Get-Item -LiteralPath $ids).Length -le 32768 -and
  ((Get-Item -LiteralPath $sql).Length+(Get-Item -LiteralPath $ids).Length+$manifestBytes.Length) -le 10420224
 ) 'Schema package exceeds component bounds or conservative 10 MiB ZIP budget.'
 [IO.File]::WriteAllBytes((Join-Path $out 'manifest.json'),$manifestBytes)
 Write-Host ('PASS exact '+$expected.Count+' migration IDs and static SQL from same candidate DLL; no Update/Seed or executables in artifact.')
}catch{if(Test-Path -LiteralPath $out){Remove-Item -LiteralPath $out -Recurse -Force};throw 'G1 static schema packaging refused.'}
finally{Remove-Item -LiteralPath $work -Recurse -Force}
