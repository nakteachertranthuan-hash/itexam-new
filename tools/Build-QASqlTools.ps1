# CI-only compilation of standalone QA SQL diagnostic and EF SQL script generator.
param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:GITHUB_REF -ne 'refs/heads/refactor/technical-audit-phase-1') { throw 'Isolated audit CI only.' }
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$output=[IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Output must be fresh.' }
if (-not $output.StartsWith([IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe output.' }
$work=Join-Path $env:RUNNER_TEMP 'qa-sql-generator-work'
if (Test-Path $work) { throw 'Generator workspace must be fresh.' }
New-Item -ItemType Directory -Path $work,$output -Force | Out-Null
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw 'Missing .NET Framework compiler.' }
$diag=Join-Path $PSScriptRoot 'QaSqlDiagnostics.cs'
$sql=Join-Path $PSScriptRoot 'qa-sql-diagnostics.sql'
$diagnosticExe=Join-Path $output 'QaSqlDiagnostics.exe'
& $csc /nologo /target:exe /optimize+ "/out:$diagnosticExe" /reference:System.Data.dll /reference:System.Xml.dll "/resource:$sql,ITExam.QaDiagnostics.sql" $diag
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $diagnosticExe)) { throw 'Diagnostic build failed.' }
# Fail-closed smoke: no argument must fail without opening a connection.
& $diagnosticExe
if ($LASTEXITCODE -ne 1) { throw 'Diagnostic did not reject no arguments.' }
# Only code and generated outputs are uploaded; copied runtime stays CI-temporary.
Copy-Item -Path (Join-Path $root 'bin\*') -Destination $work -Recurse
$gen=Join-Path $PSScriptRoot 'QaMigrationScripts.cs'
$genExe=Join-Path $work 'QaMigrationScripts.exe'
& $csc /nologo /target:exe /optimize+ "/out:$genExe" /reference:System.Data.dll "/reference:$(Join-Path $work 'EntityFramework.dll')" $gen
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $genExe)) { throw 'Generator build failed.' }
Copy-Item -LiteralPath (Join-Path $root 'itexam-v2.Tests\bin\Release\itexam-v2.Tests.exe.config') -Destination ($genExe+'.config')
& $genExe $output
if ($LASTEXITCODE -ne 0) { throw 'Migration script generation failed.' }
foreach ($required in @('full-schema-REVIEW-ONLY.sql','phase1-incremental-REVIEW-ONLY.sql','migration-ids.txt')) {
 if (-not (Test-Path (Join-Path $output $required))) { throw "Missing $required" }
}
# Warn/stop if scripts contain server-level operations or external execution. No script is executed.
foreach ($path in @('full-schema-REVIEW-ONLY.sql','phase1-incremental-REVIEW-ONLY.sql')) {
 $raw=Get-Content (Join-Path $output $path) -Raw
 if ($raw -match '(?im)^\s*(USE\s+|CREATE\s+DATABASE|DROP\s+DATABASE|ALTER\s+DATABASE)|xp_cmdshell|sp_execute_external_script|OPENROWSET\s*\(|OPENQUERY\s*\(') { throw "Server-level/external command detected in generated $path." }
 if ($raw -match '(?i)\b(STRING_AGG|TRANSLATE|CONCAT_WS|TRIM)\s*\(|CREATE\s+OR\s+ALTER') { throw "SQL 2016 compatibility review required: $path." }
}
Copy-Item -LiteralPath $diag,$sql,$gen -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'docs\qa-sql-tools.md') -Destination $output
Get-ChildItem -LiteralPath $output -File | Sort-Object Name | ForEach-Object {
 [pscustomobject]@{name=$_.Name;bytes=$_.Length;sha256=(Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
} | ConvertTo-Json | Set-Content (Join-Path $output 'manifest.json') -Encoding UTF8
Write-Host 'QA diagnostic compiled and SQL text generated; no migration execution or hosting connection.'
