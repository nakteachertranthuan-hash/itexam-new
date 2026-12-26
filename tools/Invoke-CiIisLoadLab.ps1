# Disposable GitHub-hosted Windows load lab. No production/hosting/Drive access.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'nakteachertranthuan-hash/itexam-new' -or $env:GITHUB_REF -cne 'refs/heads/refactor/technical-audit-phase-1' -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Disposable GitHub-hosted audit branch only.'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if((& git -C $repo rev-parse HEAD).Trim() -cne $env:GITHUB_SHA){throw 'Checkout mismatch.'}
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-iis-load-lab'
if(Test-Path -LiteralPath $lab){throw 'Lab directory must be fresh.'}
$report=Join-Path $lab 'report';$site=Join-Path $lab 'site';$downloads=Join-Path $lab 'downloads'
New-Item -ItemType Directory -Path $report,$site,$downloads -Force|Out-Null
$pool='ITExamLoadLab';$db='ITExam_LoadTest_CI';$sqlPort=15433;$addr="tcp:127.0.0.1,$sqlPort"
$hostName='itexam-load.staging.example';$webPort=18443;$base="https://$($hostName):$webPort"
$stage='initialization';$script:proc=$null;$script:createdPool=$false;$script:createdSite=$false
function Need($ok,$message){if(-not $ok){throw $message}}
function Mark($message){Write-Host $message;Add-Content -LiteralPath (Join-Path $report 'stages.txt') -Value ("{0:o} {1}" -f [DateTime]::UtcNow,$message) -Encoding UTF8}
function Native($exe,$arguments){& $exe @arguments;if($LASTEXITCODE -ne 0){throw "Native command failed: $([IO.Path]::GetFileName($exe)); exit=$LASTEXITCODE"}}
function Conn($catalog){
 Need ($catalog -ceq 'master' -or $catalog -ceq $db) 'Unexpected catalog.'
 return [System.Data.SqlClient.SqlConnection]::new("Data Source=$addr;Initial Catalog=$catalog;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Pooling=False;Connect Timeout=8")
}
function Query($c,$sql){$cmd=$c.CreateCommand();try{$cmd.CommandText=$sql;$cmd.CommandTimeout=30;$t=New-Object Data.DataTable;$r=$cmd.ExecuteReader();try{$t.Load($r)}finally{$r.Dispose()};return ,$t}finally{$cmd.Dispose()}}
function Exec($c,$sql){$cmd=$c.CreateCommand();try{$cmd.CommandText=$sql;$cmd.CommandTimeout=60;[void]$cmd.ExecuteNonQuery()}finally{$cmd.Dispose()}}
function Scope($c,$catalog){
 $t=Query $c "SELECT DB_NAME() AS Catalog,CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address')) AS Address,CONVERT(int,SERVERPROPERTY('IsLocalDB')) AS IsLocal,CONVERT(int,SERVERPROPERTY('ProductMajorVersion')) AS Major,CONVERT(nvarchar(128),SERVERPROPERTY('Edition')) AS Edition,CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName')) AS Instance,CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')) AS Version"
 Need ($t.Rows.Count -eq 1 -and $t.Rows[0].Catalog -ceq $catalog -and $t.Rows[0].Address -ceq '127.0.0.1' -and [int]$t.Rows[0].IsLocal -eq 0 -and [int]$t.Rows[0].Major -eq 16 -and $t.Rows[0].Edition -like 'Express*' -and $t.Rows[0].Instance -ceq 'SQLEXPRESS') 'Unexpected SQL server, catalog, version or transport.'
 return [string]$t.Rows[0].Version
}
# Block all network traffic from each lab process on every NIC except the OS IPv4 loopback.
# Microsoft New-NetFirewallRule -InterfaceAlias filters real adapters; verify active filters.
# This avoids unsupported 0-prefix address forms and also blocks non-IPv4 egress on those NICs.
$script:guardedPrograms=@{}
$script:guardedInterfaces=$null
function ExternalInterfaces {
 $loop=@(Get-NetIPAddress -AddressFamily IPv4 -IPAddress 127.0.0.1)
 Need ($loop.Count -eq 1) 'Could not identify a unique OS loopback interface.'
 $interfaces=@(Get-NetIPInterface|Where-Object{$_.InterfaceIndex -ne $loop[0].InterfaceIndex}|Select-Object -ExpandProperty InterfaceAlias -Unique|Sort-Object)
 Need ($interfaces.Count -ge 1 -and @($interfaces|Where-Object{$_ -match '[*?\[\]]'}).Count -eq 0) 'Could not identify exact non-loopback interfaces.'
 return $interfaces
}
function VerifyNetworkIsolation {
 $now=@(ExternalInterfaces)
 Need (($now -join '|') -ceq ($script:guardedInterfaces -join '|')) 'Network adapter set changed; lab stopped.'
 Need (@(Get-NetFirewallProfile|Where-Object{-not $_.Enabled}).Count -eq 0) 'Firewall inactive.'
 foreach($name in $script:guardedPrograms.Keys){
  $rule=Get-NetFirewallRule -PolicyStore ActiveStore -Name $name
  Need ($rule.Enabled.ToString() -eq 'True' -and $rule.Action.ToString() -eq 'Block' -and $rule.Direction.ToString() -eq 'Outbound') 'Firewall blocking rule inactive.'
  $iface=@(($rule|Get-NetFirewallInterfaceFilter).InterfaceAlias|Sort-Object)
  $program=($rule|Get-NetFirewallApplicationFilter).Program
  $remote=@(($rule|Get-NetFirewallAddressFilter).RemoteAddress)
  Need (($iface -join '|') -ceq ($script:guardedInterfaces -join '|') -and [Environment]::ExpandEnvironmentVariables([string]$program) -ieq $script:guardedPrograms[$name] -and $remote.Count -eq 1 -and $remote[0] -eq 'Any') 'Firewall filters do not match all physical/virtual non-loopback adapters.'
 }
}
function BlockExternal($name,$program){
 Need (Test-Path -LiteralPath $program -PathType Leaf) 'Executable missing for network guard.'
 Need (-not (Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue)) 'Unexpected existing firewall rule.'
 if($null -eq $script:guardedInterfaces){$script:guardedInterfaces=[string[]]@(ExternalInterfaces)}
 New-NetFirewallRule -Name $name -DisplayName $name -Program $program -Direction Outbound -Action Block -RemoteAddress Any -InterfaceAlias ([System.Management.Automation.WildcardPattern[]]@($script:guardedInterfaces | ForEach-Object {[System.Management.Automation.WildcardPattern]::new($_)})) -Profile Any|Out-Null
 $script:guardedPrograms[$name]=$program
 VerifyNetworkIsolation
}
function Config($root){
 @'
<appSettings><clear/>
<add key="GoogleDrive:ServiceAccountKeyPath" value="~/App_Data/QA_DISABLED_DRIVE_KEY_DO_NOT_CREATE.json"/>
<add key="GoogleEmail:ServiceAccountKeyPath" value="~/App_Data/QA_DISABLED_EMAIL_KEY_DO_NOT_CREATE.json"/>
<add key="GoogleDrive:AutoCapturePracticePdf" value="false"/>
<add key="LoadMetrics:Enabled" value="true"/>
</appSettings>
'@|Set-Content -LiteralPath (Join-Path $root 'AppSettings.config') -Encoding UTF8
 $private=Join-Path $root 'App_Data\ITExamConfig';New-Item -ItemType Directory -Path $private -Force|Out-Null
 $cs="Data Source=$addr;Initial Catalog=$db;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;MultipleActiveResultSets=True;Persist Security Info=False;Connect Timeout=8"
 ('<connectionStrings><clear/><add name="ItExamDbConnection" providerName="System.Data.SqlClient" connectionString="'+$cs+'"/></connectionStrings>')|Set-Content -LiteralPath (Join-Path $private 'connectionStrings.config') -Encoding UTF8
 $rng=[Security.Cryptography.RandomNumberGenerator]::Create()
 try{$v=New-Object byte[] 64;$d=New-Object byte[] 32;$rng.GetBytes($v);$rng.GetBytes($d);$vk=[BitConverter]::ToString($v).Replace('-','');$dk=[BitConverter]::ToString($d).Replace('-','')}finally{$rng.Dispose()}
 ('<machineKey validationKey="'+$vk+'" decryptionKey="'+$dk+'" validation="HMACSHA256" decryption="AES"/>')|Set-Content -LiteralPath (Join-Path $private 'machineKey.config') -Encoding UTF8
}
function Pids{
 $output=& (Join-Path $env:WINDIR 'System32\inetsrv\appcmd.exe') list wp "/apppool.name:$pool"
 if($LASTEXITCODE -ne 0){throw 'appcmd failed.'}
 return @($output|ForEach-Object{if($_ -match '^WP "([0-9]+)"'){[int]$Matches[1]}})
}
function OnePid{
 for($i=0;$i -lt 30;$i++){$p=@(Pids);if($p.Count -eq 1){return $p[0]};Start-Sleep -Milliseconds 500};throw 'Expected exactly one lab IIS worker.'
}
# Fresh non-admin local SAM identities; no group membership, security policy or admin-account changes.
$script:localClient=$null;$script:localWeb=$null;$script:localTools=Join-Path $lab 'local-tools'
$script:python=$null;$script:psExe=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
function NewLabIdentity([string]$sam,[string]$description){
 Need ($sam -in @('ITExamLabClient','ITExamLabWeb')) 'Unexpected local SAM identity.'
 Need (-not (Get-LocalUser -Name $sam -ErrorAction SilentlyContinue)) 'Unexpected existing local account.'
 Need ($env:COMPUTERNAME -match '^[A-Za-z0-9-]{1,15}$') 'Unexpected local host name.'
 $rng=[Security.Cryptography.RandomNumberGenerator]::Create();$bytes=New-Object byte[] 32;$secure=New-Object Security.SecureString
 try{
  $rng.GetBytes($bytes)
  foreach($ch in ('Qa!9'.ToCharArray())){$secure.AppendChar($ch)}
  foreach($ch in ([BitConverter]::ToString($bytes).Replace('-','').ToCharArray())){$secure.AppendChar($ch)}
  $secure.MakeReadOnly()
 }finally{$rng.Dispose();[Array]::Clear($bytes,0,$bytes.Length)}
 try{
  $user=New-LocalUser -Name $sam -Password $secure -Description $description -AccountExpires (Get-Date).AddHours(3)
  $identity=[pscustomobject]@{Sam=$sam;Name="$env:COMPUTERNAME\$sam";Sid=$user.SID.Value;Password=$secure;Temp=(Join-Path $lab "$sam-temp")}
  Need ($user.Enabled -and $identity.Sid -match '^S-1-5-21-[0-9-]+$') 'Expected fresh local SAM account.'
  New-Item -ItemType Directory -Path $identity.Temp|Out-Null
  Native 'icacls.exe' @($identity.Temp,'/grant',($identity.Name+':(OI)(CI)M'),'/Q')|Out-Null
  return $identity
 }catch{$secure.Dispose();throw}
}
function LocalProcess($identity,[string]$exe,[string[]]$values,[bool]$seed=$false){
 Need ($identity.Sam -in @('ITExamLabClient','ITExamLabWeb') -and $identity.Name -ceq "$env:COMPUTERNAME\$($identity.Sam)") 'Unapproved process identity.'
 Need ($exe -ieq $script:python -or $exe -ieq $script:psExe) 'Unapproved local child executable.'
 Need (@($values|Where-Object{$_ -match '["\r\n]'}).Count -eq 0) 'Ambiguous process argument refused.'
 $psi=New-Object System.Diagnostics.ProcessStartInfo
 $psi.FileName=$exe;$psi.Arguments=($values|ForEach-Object{'"'+$_+'"'}) -join ' '
 $psi.Domain=$env:COMPUTERNAME;$psi.UserName=$identity.Sam;$psi.Password=$identity.Password;$psi.LoadUserProfile=$true
 $psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;$psi.WorkingDirectory=$script:localTools
 $psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 # Minimal child environment. No CI token, GITHUB_ENV, cloud credentials, proxies or runner-account profile.
 $psi.EnvironmentVariables.Clear()
 $psi.EnvironmentVariables['SystemRoot']=$env:SystemRoot;$psi.EnvironmentVariables['WINDIR']=$env:WINDIR
 $psi.EnvironmentVariables['ComSpec']=$env:ComSpec;$psi.EnvironmentVariables['PATH']=(Join-Path $env:WINDIR 'System32')+';'+$env:WINDIR
 $psi.EnvironmentVariables['TEMP']=$identity.Temp;$psi.EnvironmentVariables['TMP']=$identity.Temp
 $psi.EnvironmentVariables['PYTHONDONTWRITEBYTECODE']='1'
 $psi.EnvironmentVariables['LAB_EXPECTED_NAME']=$identity.Name;$psi.EnvironmentVariables['LAB_EXPECTED_SID']=$identity.Sid;$psi.EnvironmentVariables['LAB_PYTHON']=$script:python
 if($seed){Need ($identity.Sam -ceq 'ITExamLabClient' -and $env:LOADTEST_PASSWORD.Length -ge 12) 'Seed credential unavailable.';$psi.EnvironmentVariables['LOADTEST_PASSWORD']=$env:LOADTEST_PASSWORD}
 $child=$null
 try{
  $child=[System.Diagnostics.Process]::Start($psi)
  Need ($null -ne $child) 'Local SAM process could not start.'
  $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
  if(-not $child.WaitForExit(120000)){try{$child.Kill()}catch{};throw 'Local SAM process exceeded 120-second bound.'}
  $out=$stdout.GetAwaiter().GetResult();$err=$stderr.GetAwaiter().GetResult()
  if($child.ExitCode -ne 0){Write-Host ('Local process exit '+$child.ExitCode);if($err.Length -gt 0){Write-Host $err};throw 'Local SAM process failed.'}
  return $out.Trim()
 }finally{if($child){$child.Dispose()};$psi.Password=$null}
}
function LocalProof($identity,[string]$phase){
 $out=LocalProcess $identity $script:psExe @('-NoProfile','-NonInteractive','-File',(Join-Path $script:localTools 'probe.ps1'))
 $r=$out|ConvertFrom-Json
 Need ($r.result -ceq 'PASS' -and $r.windowsName -ieq $identity.Name -and $r.windowsSid -ceq $identity.Sid -and $r.originalLogin -ieq $identity.Name -and $r.catalog -ceq $db -and $r.localAddress -ceq '127.0.0.1' -and $r.authScheme -ceq 'NTLM' -and $r.marker -ceq 'isolated-staging' -and $r.sysadmin -eq 0 -and $r.dbOwner -eq 0 -and $r.externalRows -eq 0) 'Local identity proof mismatch.'
 $out|Set-Content -LiteralPath (Join-Path $report "$phase-$($identity.Sam)-proof.json") -Encoding UTF8
 Mark "PASS $phase local SAM $($identity.Sam): exact SID/login, NTLM, loopback, marker, non-admin, zero Drive rows."
}
function CreateLocalProofTool {
 New-Item -ItemType Directory -Path $script:localTools|Out-Null
 foreach($file in @('seed.py','reconcile.py')){Copy-Item -LiteralPath (Join-Path $repo "loadtest\$file") -Destination $script:localTools}
 @'
$ErrorActionPreference='Stop'
$id=[System.Security.Principal.WindowsIdentity]::GetCurrent()
$principal=[System.Security.Principal.WindowsPrincipal]::new($id)
if($id.Name -ine $env:LAB_EXPECTED_NAME -or $id.User.Value -cne $env:LAB_EXPECTED_SID -or $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Actual Windows identity or privileges incorrect.'}
$env:LAB_ACTUAL_NAME=$id.Name;$env:LAB_ACTUAL_SID=$id.User.Value
& $env:LAB_PYTHON -B (Join-Path $PSScriptRoot 'probe.py')
if($LASTEXITCODE -ne 0){throw 'Local ODBC authentication/scope probe failed.'}
'@|Set-Content -LiteralPath (Join-Path $script:localTools 'probe.ps1') -Encoding UTF8
 @'
import os,json,pyodbc
c=pyodbc.connect('DRIVER={ODBC Driver 18 for SQL Server};SERVER=tcp:127.0.0.1,15433;DATABASE=ITExam_LoadTest_CI;Trusted_Connection=yes;Encrypt=yes;TrustServerCertificate=yes',timeout=5)
try:
 r=c.cursor().execute("""SELECT DB_NAME(), ORIGINAL_LOGIN(), SUSER_SNAME(),
 CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address')),
 CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme')),
 CONVERT(varchar(32),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest')),
 IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'), IS_MEMBER('db_datareader'), IS_MEMBER('db_datawriter'), IS_MEMBER('db_ddladmin'),
 CONVERT(int,SERVERPROPERTY('IsLocalDB')),CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),
 (SELECT COUNT_BIG(*) FROM dbo.PracticeDriveJobs)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeCaptureJobs)+(SELECT COUNT_BIG(*) FROM dbo.PracticeDriveFolders)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeArtifacts)+(SELECT COUNT_BIG(*) FROM dbo.StudentPractices),
 OBJECT_ID(N'dbo.ASPStateTempSessions',N'U')""").fetchone()
 expected=os.environ['LAB_EXPECTED_NAME'].casefold()
 assert r[0]=='ITExam_LoadTest_CI' and r[1].casefold()==expected and r[2].casefold()==expected and r[3]=='127.0.0.1'
 assert r[4]=='NTLM' and r[5]=='isolated-staging' and tuple(r[6:13])==(0,0,1,1,0,0,16) and r[13]==0 and r[14] is not None
 print(json.dumps(dict(result='PASS',windowsName=os.environ['LAB_ACTUAL_NAME'],windowsSid=os.environ['LAB_ACTUAL_SID'],catalog=r[0],originalLogin=r[1],localAddress=r[3],authScheme=r[4],marker=r[5],sysadmin=r[6],dbOwner=r[7],externalRows=r[13])))
finally:
 c.close()
'@|Set-Content -LiteralPath (Join-Path $script:localTools 'probe.py') -Encoding UTF8
 foreach($identity in @($script:localClient,$script:localWeb)){Native 'icacls.exe' @($script:localTools,'/grant',($identity.Name+':(OI)(CI)RX'),'/T','/Q')|Out-Null}
 Native 'icacls.exe' @($report,'/grant',($script:localClient.Name+':(OI)(CI)RX'),'/T','/Q')|Out-Null
}
function SecureWebIdentity {
 # Fresh ephemeral pool only. IIS protected config provider encrypts credentials at rest.
 # Password converted only for the in-process API setter, never arguments, file or output.
 Add-Type -Path (Join-Path $env:WINDIR 'System32\inetsrv\Microsoft.Web.Administration.dll')
 $manager=[Microsoft.Web.Administration.ServerManager]::new();$ptr=[IntPtr]::Zero
 try{
  $p=$manager.ApplicationPools[$pool]
  Need ($p -ne $null -and $p.Name -ceq $pool) 'Unexpected application pool.'
  $p.ProcessModel.IdentityType=[Microsoft.Web.Administration.ProcessModelIdentityType]::SpecificUser
  $p.ProcessModel.UserName=$script:localWeb.Name
  $ptr=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($script:localWeb.Password)
  $p.ProcessModel.Password=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
  $manager.CommitChanges()
 }finally{if($ptr -ne [IntPtr]::Zero){[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)};$manager.Dispose()}
 [xml]$hostConfig=Get-Content -LiteralPath (Join-Path $env:WINDIR 'System32\inetsrv\config\applicationHost.config') -Raw
 $node=$hostConfig.SelectSingleNode("//system.applicationHost/applicationPools/add[@name='ITExamLoadLab']/processModel")
 Need ($node -and $node.GetAttribute('userName') -ieq $script:localWeb.Name -and $node.GetAttribute('password') -match '^\[enc:.+:enc\]$') 'IIS SpecificUser config was not protected; lab stopped.'
}
function Measure($label,$students,[bool]$recycle=$false){
 VerifyNetworkIsolation
 $seed=LocalProcess $script:localClient $script:python @('-B',(Join-Path $script:localTools 'seed.py'),'--database',$db,'--port',[string]$sqlPort,'--run',$label,'--students',[string]$students) $true
 $f=$seed|ConvertFrom-Json
 Need ($f.QA_PREFIX -ceq "lt_$label" -and [int]$f.STUDENTS -eq $students -and [int]$f.examId -gt 0) 'Unexpected fixture.'
 $env:STAGING_HOSTS=$hostName;$env:TARGET_URL=$base;$env:QA_PREFIX=$f.QA_PREFIX;$env:STUDENTS=[string]$students
 $env:EXAM_ID=[string]$f.examId;$env:MODE='exam';$env:LOGIN_WINDOW_SECONDS='90';$env:WORK_SECONDS='120'
 $env:SAVE_EVERY_SECONDS=if($recycle){'15'}else{'5'}
 $env:K6_NO_USAGE_REPORT='true';$env:K6_INSECURE_SKIP_TLS_VERIFY='false'
 $evidence=Join-Path $report "$label-evidence.log";$summary=Join-Path $report "$label-summary.json"
 $arguments=@('run','--log-format=raw','--console-output',('"'+$evidence+'"'),'--summary-export',('"'+$summary+'"'),'"--summary-trend-stats=avg,min,med,max,p(90),p(95),p(99)"','"loadtest/exam.js"')
 Mark "START $label with $students ordinary exam VUs."
 $script:proc=Start-Process -FilePath $script:k6 -ArgumentList $arguments -PassThru -RedirectStandardOutput (Join-Path $report "$label-stdout.log") -RedirectStandardError (Join-Path $report "$label-stderr.log")
 if($recycle){
  $deadline=[DateTime]::UtcNow.AddSeconds(135);$acked=$false
  while([DateTime]::UtcNow -lt $deadline -and -not $script:proc.HasExited){
   if((Test-Path -LiteralPath $evidence) -and (Select-String -LiteralPath $evidence -Pattern 'ITEXAM_ACK ' -Quiet)){$acked=$true;break};Start-Sleep -Milliseconds 200
  }
  Need $acked 'No autosave ACK before controlled IIS recycle.'
  $before=OnePid
  Restart-WebAppPool -Name $pool
  $warm=Invoke-WebRequest -UseBasicParsing -Uri "$base/Home/Privacy" -MaximumRedirection 0 -TimeoutSec 30
  Need ($warm.StatusCode -eq 200) 'Post-recycle warmup failed.'
  $after=OnePid
  Need ($before -ne $after) 'IIS worker PID did not change.'
  Mark "IIS controlled recycle: old PID $before, new PID $after; pre-recycle ACK recorded."
 }
 Need ($script:proc.WaitForExit(330000)) 'k6 process exceeded bounded wait.'
 $exit=$script:proc.ExitCode;$script:proc.Dispose();$script:proc=$null
 Need (Test-Path -LiteralPath $summary) 'k6 summary not produced.'
 $s=Get-Content -LiteralPath $summary -Raw|ConvertFrom-Json
 $save=$s.metrics.'http_req_duration{name:save}'.'p(95)';$submit=$s.metrics.'http_req_duration{name:submit}'.'p(95)'
 if($null -eq $save){$save=$s.metrics.'http_req_duration{name:save}'.values.'p(95)'};if($null -eq $submit){$submit=$s.metrics.'http_req_duration{name:submit}'.values.'p(95)'}
 Mark "$label exit=$exit; p95 save=$save ms, submit=$submit ms; co-located synthetic lab only."
 Need ($exit -eq 0) "k6 failed tier $label; subsequent tiers NOT RUN."
 $r=LocalProcess $script:localClient $script:python @('-B',(Join-Path $script:localTools 'reconcile.py'),'--database',$db,'--port',[string]$sqlPort,'--prefix',[string]$f.QA_PREFIX,'--exam-id',[string]$f.examId,'--students',[string]$students,'--mode','exam','--evidence',$evidence)
 $r|Set-Content -LiteralPath (Join-Path $report "$label-reconciliation.json") -Encoding UTF8
 Need (($r|ConvertFrom-Json).result -ceq 'PASS') "SQL reconciliation failed: $label."
 if($recycle){Need (@(Select-String -LiteralPath $evidence -Pattern 'ITEXAM_ACK ').Count -ge 2) 'Multiple ACKs over recycle expected.';Mark 'PASS controlled ordinary-exam session recycle, not Drive worker recovery.'}
 Mark "PASS $label k6 plus SQL reconciliation."
}
try{
 Set-Location $repo;Add-Type -AssemblyName System.Data
 Need ((Get-PSDrive -Name C).Free -ge 8GB) 'Insufficient system drive space (8 GiB minimum).'
 foreach($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH','GOOGLE_APPLICATION_CREDENTIALS','K6_CLOUD_TOKEN','K6_CLOUD_STACK_ID','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){[Environment]::SetEnvironmentVariable($key,$null,'Process')}
 $stage='restore/build';Config $repo
 Native 'nuget.exe' @('restore','itexam-v2.sln','-NonInteractive')
 $vswhere=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
 $msbuild=(& $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe'|Select-Object -First 1)
 Need (Test-Path -LiteralPath $msbuild) 'MSBuild missing.'
 Native $msbuild @('itexam-v2.sln','/m','/p:Configuration=Release','/p:MvcBuildViews=true','/verbosity:minimal')
 Native 'node.exe' @('loadtest/test_staging.mjs');Native 'python.exe' @('-B','loadtest/test_reconcile.py')
 Mark 'PASS Release/Razor build and offline guard tests.'
 $stage='generate 42-migration schema (no Update or Seed)'
 $localdb=Get-Command SqlLocalDB.exe -ErrorAction SilentlyContinue
 $ld=if($localdb){$localdb.Source}else{(Get-ChildItem "$env:ProgramFiles\Microsoft SQL Server" -Filter SqlLocalDB.exe -Recurse -ErrorAction SilentlyContinue|Sort-Object FullName -Descending|Select-Object -First 1).FullName}
 Need (Test-Path -LiteralPath $ld) 'LocalDB tool not found.'
 Native $ld @('create','ITExam_CI');Native $ld @('start','ITExam_CI')
 $probe=[System.Data.SqlClient.SqlConnection]::new('Data Source=(localdb)\ITExam_CI;Initial Catalog=master;Integrated Security=True;Pooling=False;Connect Timeout=10')
 try{$probe.Open();$t=Query $probe "SELECT CONVERT(int,SERVERPROPERTY('IsLocalDB')) AS IsLocal";Need ([int]$t.Rows[0].IsLocal -eq 1) 'Expected private LocalDB.'}finally{$probe.Dispose()}
 $env:ITEXAM_MIGRATION_TEST_SQL='Data Source=(localdb)\ITExam_CI;Initial Catalog=ITExam_Migration_LoadLab;Integrated Security=True;Pooling=False;Connect Timeout=10'
 $gen=Join-Path $lab 'generator';New-Item -ItemType Directory -Path $gen|Out-Null
 Copy-Item -Path (Join-Path $repo 'bin\*') -Destination $gen -Recurse
 $genExe=Join-Path $gen 'QaMigrationScripts.exe'
 Native (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') @('/nologo','/target:exe',"/out:$genExe",'/reference:System.Data.dll',"/reference:$(Join-Path $gen 'EntityFramework.dll')",(Join-Path $repo 'tools\QaMigrationScripts.cs'))
 @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
<configSections><section name="entityFramework" type="System.Data.Entity.Internal.ConfigFile.EntityFrameworkSection, EntityFramework" requirePermission="false"/></configSections>
<connectionStrings><add name="ItExamDbConnection" connectionString="Data Source=(localdb)\ITExam_CI;Initial Catalog=ITExam_CI_Unused;Integrated Security=True" providerName="System.Data.SqlClient"/></connectionStrings>
<entityFramework><providers><provider invariantName="System.Data.SqlClient" type="System.Data.Entity.SqlServer.SqlProviderServices, EntityFramework.SqlServer"/></providers></entityFramework>
</configuration>
'@|Set-Content -LiteralPath "$genExe.config" -Encoding UTF8
 $generated=Join-Path $lab 'generated';Native $genExe @($generated)
 $schema=Join-Path $generated 'full-schema-REVIEW-ONLY.sql';$raw=Get-Content -LiteralPath $schema -Raw
 Need ($raw -notmatch '(?im)^\s*(USE\s+|CREATE\s+DATABASE|DROP\s+DATABASE|ALTER\s+DATABASE)|xp_cmdshell|sp_execute_external_script|OPENROWSET\s*\(|OPENQUERY\s*\(') 'Unsafe schema content.'
 Need (@(Get-Content -LiteralPath (Join-Path $generated 'migration-ids.txt')).Count -eq 42) 'Unexpected migration count.'
 Mark 'PASS generated 42 migration schema from exact app.'
 $stage='install SQL Express'
 Need ((Get-PSDrive -Name C).Free -ge 7GB) 'Insufficient remaining disk for full SQL Express.'
 Need (-not (Get-Service -Name 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue)) 'Unexpected preexisting SQL instance.'
 $installer=Join-Path $downloads 'SQL2022-SSEI-Expr.exe'
 # Microsoft official download ID 108838 + pinned sha from official Microsoft WinGet package manifest.
 Invoke-WebRequest -UseBasicParsing -Uri 'https://download.microsoft.com/download/29654887-7cde-4397-bba3-d7f087970845/SQL2022-SSEI-Expr.exe' -OutFile $installer -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ceq 'E2B8E8AAD30D8B1A1922C6C0976C806F0A2E08D04B2DE100A9D70B9F94750BB1') 'SQL installer checksum mismatch.'
 Need ((Get-AuthenticodeSignature -LiteralPath $installer).Status -eq 'Valid') 'SQL installer signature unverified.'
 $p=Start-Process -FilePath $installer -ArgumentList @('/IACCEPTSQLSERVERLICENSETERMS','/ENU','/ACTION=Install','/quiet') -PassThru
 if(-not $p.WaitForExit(900000)){throw 'SQL install exceeded 15 minutes.'}
 Need ($p.ExitCode -eq 0) "SQL install failed or requires reboot, exit=$($p.ExitCode)."
 $service='MSSQL$SQLEXPRESS'
 Need (Get-Service -Name $service -ErrorAction SilentlyContinue) 'Full SQL Express service not available.'
 $instance=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL').SQLEXPRESS
 Need ($instance -ceq 'MSSQL16.SQLEXPRESS') 'Unexpected SQL Express registry instance.'
 $tcp="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer\SuperSocketNetLib\Tcp"
 Set-ItemProperty -LiteralPath $tcp -Name Enabled -Value 1;Set-ItemProperty -LiteralPath $tcp -Name ListenOnAllIps -Value 0
 $loop=@()
 foreach($ip in (Get-ChildItem -LiteralPath $tcp|Where-Object{$_.PSChildName -match '^IP[0-9]+$'})){
  $value=Get-ItemProperty -LiteralPath $ip.PSPath
  if($value.IpAddress -eq '127.0.0.1'){$loop+=@($ip);Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value 1;Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpDynamicPorts -Value '';Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpPort -Value ([string]$sqlPort)}else{Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value 0}
 }
 Need ($loop.Count -eq 1) 'SQL loopback IP not uniquely present.'
 Restart-Service -Name $service -Force
 $ready=$false
 for($i=0;$i -lt 10 -and -not $ready;$i++){$master=Conn 'master';try{$master.Open();$version=Scope $master 'master';$ready=$true}catch{if($i -eq 9){throw};Start-Sleep -Seconds 3}finally{$master.Dispose()}}
 Need $ready 'Full SQL TCP health failed.'
 $listeners=@(Get-NetTCPConnection -LocalPort $sqlPort -State Listen -ErrorAction SilentlyContinue)
 Need ($listeners.Count -ge 1 -and @($listeners|Where-Object{$_.LocalAddress -ne '127.0.0.1'}).Count -eq 0) 'SQL not bound exclusively to IPv4 loopback.'
 Mark "PASS full SQL Express $version TCP loopback."
 $stage='create isolated fixture'
 $master=Conn 'master';try{
  $master.Open();[void](Scope $master 'master')
  $t=Query $master "SELECT CASE WHEN DB_ID(N'ITExam_LoadTest_CI') IS NULL THEN 1 ELSE 0 END AS Fresh"
  Need ([int]$t.Rows[0].Fresh -eq 1) 'Existing fixture DB.'
  Exec $master 'CREATE DATABASE [ITExam_LoadTest_CI]';Exec $master 'ALTER DATABASE [ITExam_LoadTest_CI] SET COMPATIBILITY_LEVEL=130'
 }finally{$master.Dispose()}
 Native 'sqlcmd.exe' @('-S',$addr,'-d',$db,'-E','-C','-b','-i',$schema)
 $c=Conn $db;try{$c.Open();[void](Scope $c $db);$t=Query $c "SELECT COUNT(*) AS Migrations FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration'";Need ([int]$t.Rows[0].Migrations -eq 42) 'Schema migration count not 42.';Exec $c "EXEC sys.sp_addextendedproperty @name=N'ITExam.LoadTest',@value=N'isolated-staging'"}finally{$c.Dispose()}
 Mark 'PASS fresh isolated marker database.'
 $stage='install k6 and full IIS'
 $odbc=Join-Path $downloads 'msodbcsql18.msi'
 # Microsoft WinGet manifest Microsoft.msodbcsql.18 v18.7.1.1, US x64; explicit official download and SHA.
 Invoke-WebRequest -UseBasicParsing -Uri 'https://download.microsoft.com/download/d624e1c6-293b-4d6f-91b8-6e515a5d6a77/amd64/1033/msodbcsql.msi' -OutFile $odbc -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $odbc -Algorithm SHA256).Hash -ceq '21EF69E4B942F18ACED55FA7C3A8D7263004E113A96690BAC7509645E1B1A310') 'ODBC driver installer checksum mismatch.'
 Need ((Get-AuthenticodeSignature -LiteralPath $odbc).Status -eq 'Valid') 'ODBC driver signature unverified.'
 $odbcInstall=Start-Process -FilePath msiexec.exe -ArgumentList @('/i',('"'+$odbc+'"'),'/quiet','/norestart','IACCEPTMSODBCSQLLICENSETERMS=YES') -PassThru
 Need ($odbcInstall.WaitForExit(180000) -and $odbcInstall.ExitCode -eq 0) 'ODBC driver setup failed or needs restart.'
 Native 'python.exe' @('-m','pip','install','--disable-pip-version-check','--only-binary=:all:','pyodbc==5.2.0')
 Native 'python.exe' @('-c',"import pyodbc; assert 'ODBC Driver 18 for SQL Server' in pyodbc.drivers()")
 $kzip=Join-Path $downloads 'k6.zip'
 Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/grafana/k6/releases/download/v1.3.0/k6-v1.3.0-windows-amd64.zip' -OutFile $kzip -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $kzip -Algorithm SHA256).Hash.ToLowerInvariant() -ceq '06a15d69869efb9261e6c132af64078731ad7d048095eaca05198daacb17686d') 'k6 official release checksum mismatch.'
 Expand-Archive -LiteralPath $kzip -DestinationPath (Join-Path $downloads 'k6')
 $script:k6=(Get-ChildItem -LiteralPath (Join-Path $downloads 'k6') -Filter k6.exe -Recurse -File|Select-Object -First 1).FullName
 Native $script:k6 @('version')
 Import-Module ServerManager
 $f=Install-WindowsFeature -Name Web-Server,Web-Asp-Net45,Web-Scripting-Tools,Web-AppInit -IncludeManagementTools
 Need ($f.Success -and $f.RestartNeeded.ToString() -eq 'No') 'IIS features unavailable or reboot needed.'
 Import-Module WebAdministration
 Need (-not (Test-Path "IIS:\AppPools\$pool") -and -not (Test-Path "IIS:\Sites\$pool")) 'Existing lab pool/site.'
 foreach($n in @('bin','Views','Content','Scripts','Resources','Global.asax','Web.config','favicon.ico')){if(Test-Path -LiteralPath (Join-Path $repo $n)){Copy-Item -LiteralPath (Join-Path $repo $n) -Destination $site -Recurse}}
 Config $site
 [xml]$web=Get-Content -LiteralPath (Join-Path $site 'Web.config') -Raw
 $web.configuration.'system.web'.compilation.SetAttribute('debug','false')
 $web.configuration.'system.web'.customErrors.SetAttribute('mode','RemoteOnly')
 $web.configuration.'system.webServer'.modules.SetAttribute('runAllManagedModulesForAllRequests','true')
 $web.Save((Join-Path $site 'Web.config'))
 Need (@(Get-ChildItem -LiteralPath $site -Recurse -File|Where-Object{$_.Name -match '^(keys_sa|SA)\.json$'}).Count -eq 0) 'External key files forbidden.'
 $hosts=Join-Path $env:WINDIR 'System32\drivers\etc\hosts'
 Need ((Get-Content -LiteralPath $hosts -Raw) -notmatch [regex]::Escape($hostName)) 'Existing lab hosts entry.'
 Add-Content -LiteralPath $hosts -Value @('',('127.0.0.1 '+$hostName)) -Encoding ASCII
 $resolved=@([System.Net.Dns]::GetHostAddresses($hostName))
 Need ($resolved.Count -eq 1 -and $resolved[0].ToString() -eq '127.0.0.1') 'Lab hostname is not exclusively loopback.'
 $cert=New-SelfSignedCertificate -DnsName $hostName -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(1)
 $certfile=Join-Path $lab 'lab.cer';Export-Certificate -Cert $cert -FilePath $certfile|Out-Null;Import-Certificate -FilePath $certfile -CertStoreLocation Cert:\LocalMachine\Root|Out-Null
 New-WebAppPool -Name $pool|Out-Null;$script:createdPool=$true
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedRuntimeVersion -Value 'v4.0'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedPipelineMode -Value 'Integrated'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.identityType -Value 'ApplicationPoolIdentity'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.maxProcesses -Value 1
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $false
 Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'OnDemand'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name recycling.disallowOverlappingRotation -Value $true
 if((Get-WebAppPoolState -Name $pool).Value -eq 'Started'){Stop-WebAppPool -Name $pool}
 $stage='create two local non-admin Windows SAM identities and session schema'
 $script:python=(Get-Command python.exe -ErrorAction Stop).Source
 $script:localClient=NewLabIdentity 'ITExamLabClient' 'Disposable synthetic SQL seed/reconciliation client'
 $script:localWeb=NewLabIdentity 'ITExamLabWeb' 'Disposable synthetic IIS application worker'
 SecureWebIdentity
 if((Get-WebAppPoolState -Name $pool).Value -eq 'Started'){Stop-WebAppPool -Name $pool}
 CreateLocalProofTool
 $master=Conn 'master';try{
  $master.Open();[void](Scope $master 'master')
  foreach($identity in @($script:localClient,$script:localWeb)){Exec $master "CREATE LOGIN [$($identity.Name)] FROM WINDOWS WITH DEFAULT_DATABASE=[$db]"}
 }finally{$master.Dispose()}
 $c=Conn $db;try{
  $c.Open();[void](Scope $c $db)
  foreach($identity in @($script:localClient,$script:localWeb)){Exec $c "CREATE USER [$($identity.Name)] FOR LOGIN [$($identity.Name)] WITH DEFAULT_SCHEMA=dbo; ALTER ROLE db_datareader ADD MEMBER [$($identity.Name)]; ALTER ROLE db_datawriter ADD MEMBER [$($identity.Name)];"}
  # Pre-create exact v1.1 provider disk session table; no db_ddladmin/db_owner runtime grants.
  Exec $c 'CREATE TABLE dbo.ASPStateTempSessions (SessionId nvarchar(88) NOT NULL PRIMARY KEY CLUSTERED, Created datetime NOT NULL DEFAULT GETUTCDATE(), Expires datetime NOT NULL, LockDate datetime NOT NULL, LockDateLocal datetime NOT NULL, LockCookie int NOT NULL, Timeout int NOT NULL, Locked bit NOT NULL, SessionItemLong image NULL, Flags int NOT NULL DEFAULT 0); CREATE NONCLUSTERED INDEX Index_Expires ON dbo.ASPStateTempSessions(Expires);'
 }finally{$c.Dispose()}
 Native 'icacls.exe' @($site,'/grant',($script:localWeb.Name+':(OI)(CI)RX'),'/T','/Q')
 Native 'icacls.exe' @((Join-Path $site 'App_Data'),'/grant',($script:localWeb.Name+':(OI)(CI)M'),'/T','/Q')
 Need ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped' -and -not (Test-Path "IIS:\Sites\$pool")) 'Site/pool must remain stopped or absent before firewall.'
 $stage='pre-isolation local SAM integrated authentication'
 LocalProof $script:localClient 'pre-block';LocalProof $script:localWeb 'pre-block'
 $stage='enforce and verify non-loopback outbound firewall'
 Need (@(Get-NetFirewallProfile|Where-Object{-not $_.Enabled}).Count -eq 0) 'Firewall inactive.'
 BlockExternal 'ITExamLoadLab-IIS' (Join-Path $env:WINDIR 'System32\inetsrv\w3wp.exe')
 BlockExternal 'ITExamLoadLab-k6' $script:k6
 $sqlpid=(Get-CimInstance Win32_Service|Where-Object{$_.Name -ceq $service}).ProcessId
 BlockExternal 'ITExamLoadLab-SQL' (Get-Process -Id $sqlpid).Path
 BlockExternal 'ITExamLoadLab-ClientPython' $script:python
 VerifyNetworkIsolation
 Mark 'PASS non-loopback outbound firewall filters active for IIS, SQL, k6 and local Python.'
 $stage='post-isolation local SAM integrated authentication'
 LocalProof $script:localClient 'post-block';LocalProof $script:localWeb 'post-block'
 VerifyNetworkIsolation
 Need ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped' -and -not (Test-Path "IIS:\Sites\$pool")) 'Site/pool closed gate failed.'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $true
 Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'AlwaysRunning'
 New-Website -Name $pool -PhysicalPath $site -ApplicationPool $pool -IPAddress 127.0.0.1 -Port $webPort -HostHeader $hostName -Ssl|Out-Null
 $script:createdSite=$true
 (Get-WebBinding -Name $pool -Protocol https).AddSslCertificate($cert.Thumbprint,'my')
 if((Get-WebAppPoolState -Name $pool).Value -ne 'Started'){Start-WebAppPool -Name $pool};if((Get-Website -Name $pool).State -ne 'Started'){Start-WebSite -Name $pool}
 $bindings=@(Get-WebBinding -Name $pool)
 Need ($bindings.Count -eq 1 -and $bindings[0].protocol -eq 'https' -and $bindings[0].bindingInformation -ceq "127.0.0.1:$($webPort):$hostName") 'Unexpected IIS bindings.'
 $stage='full IIS HTTPS app boot'
 $r=Invoke-WebRequest -UseBasicParsing -Uri "$base/Account/Login" -MaximumRedirection 0 -TimeoutSec 90
 Need ($r.StatusCode -eq 200 -and $r.Content.Contains('__RequestVerificationToken')) 'Expected real login form unavailable.'
 $runtimePid=OnePid
 $worker=Get-CimInstance Win32_Process -Filter "ProcessId=$runtimePid"
 $owner=Invoke-CimMethod -InputObject $worker -MethodName GetOwnerSid
 Need ($owner.ReturnValue -eq 0 -and $owner.Sid -ceq $script:localWeb.Sid) 'IIS worker does not actually run as the verified local web SID.'
 Mark 'PASS IIS worker process owner is the exact verified local web SID.'
 LocalProof $script:localClient 'post-boot';LocalProof $script:localWeb 'post-boot'
 Mark 'PASS full IIS HTTPS login and isolated zero-Drive fixture.'
 $b=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();try{$rng.GetBytes($b)}finally{$rng.Dispose()}
 $env:LOADTEST_PASSWORD='QA!' + [Convert]::ToBase64String($b);Write-Output "::add-mask::$env:LOADTEST_PASSWORD"
 $stage='one ordinary exam controlled IIS recycle';Measure 'recycle1' 1 $true
 foreach($tier in @(30,100,150)){$stage="ordinary exam load $tier";Measure "exam$tier" $tier}
 Mark 'PASS lab tiers + ordinary session recycle. Actual Plesk/Drive/production capacity NOT RUN.'
}catch{
 Mark "STOP stage=$stage; later tiers NOT RUN. Error type=$($_.Exception.GetType().Name)."
 Write-Host $_.Exception.Message
 throw
}finally{
 [Environment]::SetEnvironmentVariable('LOADTEST_PASSWORD',$null,'Process')
 if($script:proc){try{if(-not $script:proc.HasExited){$script:proc.Kill()};$script:proc.Dispose()}catch{}}
 if($script:createdSite){try{Stop-WebSite -Name $pool -ErrorAction Stop}catch{}}
 if($script:createdPool){try{Stop-WebAppPool -Name $pool -ErrorAction Stop}catch{}}
 foreach($identity in @($script:localClient,$script:localWeb)){if($identity){$identity.Password.Dispose()}}
 # Only synthetic metrics, ACK logs and summaries. Never upload config, keys, DB files, or certificate.
 $data=Join-Path $site 'App_Data';if(Test-Path -LiteralPath $data){Get-ChildItem -LiteralPath $data -Filter 'itexam-load-metrics.jsonl*' -File -ErrorAction SilentlyContinue|Copy-Item -Destination $report -ErrorAction Continue}
 # Hosted VM is destroyed automatically; never touch any user or hosting machine.
}
