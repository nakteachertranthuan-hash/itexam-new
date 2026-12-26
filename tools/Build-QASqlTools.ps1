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
# Parse AND execute every fixed dynamic SELECT on an isolated compatibility-level-130 fixture.
# This exact catalog name exists only inside the disposable CI LocalDB instance.
# Never use a caller-supplied connection string, a network server, or any real QA database.
function Invoke-FixtureCommand($connection, [string]$text) {
 $command=$connection.CreateCommand()
 try { $command.CommandText=$text; $command.CommandTimeout=30; [void]$command.ExecuteNonQuery() }
 finally { $command.Dispose() }
}
$master=[System.Data.SqlClient.SqlConnection]::new('Data Source=(localdb)\ITExam_CI;Initial Catalog=master;Integrated Security=True;Pooling=False;Connect Timeout=10')
$fixture=$null
$created=$false
$diagnosticBatch=Get-Content -LiteralPath $sql -Raw
try {
 $master.Open()
 $guard=$master.CreateCommand()
 try {
  $guard.CommandText="SELECT CASE WHEN CAST(SERVERPROPERTY('IsLocalDB') AS int)=1 AND DB_ID(N'nhtuymh5_test_ai') IS NULL THEN 1 ELSE 0 END"
  if ([int]$guard.ExecuteScalar() -ne 1) { throw 'Expected private LocalDB and a fresh diagnostic fixture.' }
 } finally { $guard.Dispose() }
 # The real diagnostic must reject a wrong database before any results.
 $wrong=$master.CreateCommand()
 try {
  $wrong.CommandText=$diagnosticBatch
  $rejected=$false
  try { $reader=$wrong.ExecuteReader(); $reader.Dispose() }
  catch {
   $errorDetail=$_.Exception
   while ($null -ne $errorDetail.InnerException -and $errorDetail -isnot [System.Data.SqlClient.SqlException]) { $errorDetail=$errorDetail.InnerException }
   if ($errorDetail -isnot [System.Data.SqlClient.SqlException] -or $errorDetail.Number -ne 50001) { throw }
   $rejected=$true
  }
  if (-not $rejected) { throw 'Diagnostic failed to reject the wrong catalog.' }
 } finally { $wrong.Dispose() }
 Invoke-FixtureCommand $master 'CREATE DATABASE [nhtuymh5_test_ai]'
 $created=$true
 Invoke-FixtureCommand $master 'ALTER DATABASE [nhtuymh5_test_ai] SET COMPATIBILITY_LEVEL=130'
 $fixture=[System.Data.SqlClient.SqlConnection]::new('Data Source=(localdb)\ITExam_CI;Initial Catalog=nhtuymh5_test_ai;Integrated Security=True;Pooling=False;Connect Timeout=10')
 $fixture.Open()
 Invoke-FixtureCommand $fixture 'CREATE TABLE dbo.__MigrationHistory (MigrationId nvarchar(150), ContextKey nvarchar(300), ProductVersion nvarchar(32))'
 Invoke-FixtureCommand $fixture "INSERT dbo.__MigrationHistory VALUES (N'fixture', N'fixture', N'6.5.2')"
 Invoke-FixtureCommand $fixture 'CREATE TABLE dbo.Exams (AllowStudentViewResult bit NOT NULL)'
 Invoke-FixtureCommand $fixture 'CREATE TABLE dbo.ExamAttemptAnswers (AnswerRevision bigint NOT NULL)'
 $tables=@('Users','ExamAttempts','PracticeDriveJobs','ExamPracticeCaptureJobs','ExamPracticeArtifacts','StudentPractices')
 foreach ($table in $tables) {
  Invoke-FixtureCommand $fixture "CREATE TABLE dbo.[$table] (Id int NOT NULL)"
  Invoke-FixtureCommand $fixture "INSERT dbo.[$table] (Id) VALUES (1)"
 }
 $command=$fixture.CreateCommand()
 try {
  $command.CommandText=$diagnosticBatch
  $reader=$command.ExecuteReader()
  try {
   $observed=@{}
   $historyVerified=$false
   do {
    if ($reader.FieldCount -eq 3 -and $reader.GetName(0) -eq 'MigrationId') {
     if (-not $reader.Read() -or $reader.GetString(0) -ne 'fixture' -or $reader.Read()) { throw 'Unexpected migration history result.' }
     $historyVerified=$true
    }
    if ($reader.FieldCount -eq 2 -and $reader.GetName(0) -eq 'TableName' -and $reader.GetName(1) -eq 'RowCount') {
     if (-not $reader.Read()) { throw 'Missing count result.' }
     $name=$reader.GetString(0)
     if ($tables -notcontains $name -or $observed.ContainsKey($name) -or $reader.GetInt64(1) -ne 1) { throw 'Unexpected diagnostic count.' }
     $observed[$name]=1
     if ($reader.Read()) { throw 'Diagnostic returned unexpected row data.' }
    }
   } while ($reader.NextResult())
   if (-not $historyVerified) { throw 'Diagnostic migration history branch did not run.' }
   if ($observed.Count -ne $tables.Count) { throw 'Not every diagnostic count branch ran.' }
  } finally { $reader.Dispose() }
 } finally { $command.Dispose() }
 # Check the read-only diagnostic did not change fixture data.
 foreach ($table in $tables) {
  $check=$fixture.CreateCommand()
  try { $check.CommandText="SELECT COUNT_BIG(*) FROM dbo.[$table] WHERE Id=1"; if ([long]$check.ExecuteScalar() -ne 1) { throw 'Fixture data changed.' } }
  finally { $check.Dispose() }
 }
 Write-Host 'PASS: diagnostic rejected wrong catalog and executed all six aggregate SELECTs in compatibility level 130 on private LocalDB.'
} finally {
 if ($null -ne $fixture) { $fixture.Dispose() }
 try { if ($created) { Invoke-FixtureCommand $master 'DROP DATABASE [nhtuymh5_test_ai]' } }
 finally { $master.Dispose() }
}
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
# Test the exact review-only QA guard on another freshly-created private fixture.
$guarded=Join-Path $root 'docs\guarded-40-to-42-REVIEW-ONLY.sql'
$guardTest=Join-Path $PSScriptRoot 'TestQaGuardedMigration.cs'
$guardTestExe=Join-Path $work 'TestQaGuardedMigration.exe'
if ((Get-FileHash -LiteralPath $guarded -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'f8e111786965eb06aeed1832a226723fb261a31e9815871668898d3a350585e1') { throw 'Guarded migration review file hash changed.' }
& $csc /nologo /target:exe /optimize+ "/out:$guardTestExe" /reference:System.Data.dll "/reference:$(Join-Path $work 'EntityFramework.dll')" $guardTest
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $guardTestExe)) { throw 'Guarded fixture build failed.' }
Copy-Item -LiteralPath ($genExe+'.config') -Destination ($guardTestExe+'.config')
& $guardTestExe $guarded
if ($LASTEXITCODE -ne 0) { throw 'Guarded 40-to-42 fixture validation failed.' }
Copy-Item -LiteralPath $guarded,$guardTest -Destination $output
Copy-Item -LiteralPath $diag,$sql,$gen -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'docs\qa-sql-tools.md') -Destination $output
Get-ChildItem -LiteralPath $output -File | Sort-Object Name | ForEach-Object {
 [pscustomobject]@{name=$_.Name;bytes=$_.Length;sha256=(Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
} | ConvertTo-Json | Set-Content (Join-Path $output 'manifest.json') -Encoding UTF8
Write-Host 'QA diagnostic compiled and SQL text generated; no migration execution or hosting connection.'
