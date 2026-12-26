# Dormant G1+ disposable full IIS/SQL route lab. No actual lock/no run workflow is shipped.
# Reuses reviewed Phase1 mechanics under new exact source/artifact/schema pins; Phase1 files unchanged.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ApprovedLockSha256)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'G1RouteLabPins.ps1')
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$lock=Read-ITExamG1ApprovedLock $repo $ApprovedLockSha256
# This instrumentation is for the separately approved latest 47-migration candidate only.
$reviewed47=@($lock.schema.migration_ids)
Assert-ITExamG1Condition ($reviewed47.Count -eq 47 -and $reviewed47[44] -ceq '202612261525000_AddPracticeDrawingUploadOutbox' -and
 $reviewed47[45] -ceq '202612261535000_AddPracticeWriterIntentJournal' -and $reviewed47[46] -ceq '202612261545000_AddWrongPracticeSnapshotIdentity') 'Only an explicitly reviewed exact 47-migration lock may run this instrumented harness.'
foreach($token in @('CI_G1_ARTIFACT_TOKEN','CI_SCHEMA_TOKEN','CI_RUNTIME_TOKEN','GITHUB_TOKEN')){
 Assert-ITExamG1Condition ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($token,'Process'))) 'Artifact token must be absent before runtime lab.'
}
$pinnedRoot=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-g1-route-pinned'
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-iis-load-lab'
if(Test-Path -LiteralPath $lab){throw 'Lab directory must be fresh.'}
$report=Join-Path $lab 'report';$site=Join-Path $lab 'site';$downloads=Join-Path $lab 'downloads'
New-Item -ItemType Directory -Path $report,$site,$downloads -Force|Out-Null
$pool='ITExamLoadLab';$db='ITExam_LoadTest_CI';$sqlPort=15433;$addr="tcp:127.0.0.1,$sqlPort"
$hostName='itexam-load.staging.example';$webPort=18443;$base="https://$($hostName):$webPort"
$stage='initialization';$script:detail='initialization';$script:proc=$null;$script:createdPool=$false;$script:createdSite=$false
$script:createdSql=$false;$script:ownedSqlState=$null;$script:sqlInstallAttempted=$false;$script:createdDb=$false;$script:pinnedOwned=$false;$script:hostsTouched=$false;$script:hostsBefore=$null;$script:hostsAfterHash=$null
$service=$null;$instance=$null;$sqlRoot=$null;$hosts=$null;$cert=$null;$runtimeWorker=$null;$webSid=$null
$script:fixturePassword=$null;$script:cleanupPassword=$null;$script:cleanupCreated=$false
$script:cleanupPrincipalDisabled=$false;$script:cleanupPrincipalDropped=$false;$script:cleanupMsdbUserRetained=$false
$script:ownedFixtureDbRemoved=$false;$script:ownedTwoScopedLoginsRemoved=$false;$script:sqlWindowsOnlyRestored=$false
$script:sqlCleanupStage='not-started';$script:cleanupFailures=New-Object Collections.Generic.List[string]
$script:iisCleanupStage='not-started';$script:iisCleanupDetail='none';$script:iisCleanupActive=$false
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
# Fresh MWA snapshot, validated on the separate disposable FunctionalQA lab.
# No appcmd, no treating a failed enumeration as zero workers.
function ReadOwnedIisState{
 if($script:iisCleanupActive){$script:iisCleanupDetail='creation-flags'}
 Need ($script:createdPool -and $script:createdSite -and $pool -ceq 'ITExamLoadLab') 'Only the owned disposable IIS resources may be inspected.'
 if($script:iisCleanupActive){$script:iisCleanupDetail='mwa-open'}
 $manager=[Microsoft.Web.Administration.ServerManager]::new()
 try{
  if($script:iisCleanupActive){$script:iisCleanupDetail='site-pool-identity'}
  $siteObj=$manager.Sites[$pool];$poolObj=$manager.ApplicationPools[$pool]
  Need ($null -ne $siteObj -and $null -ne $poolObj -and $siteObj.Name -ceq $pool -and $poolObj.Name -ceq $pool) 'Owned site/pool missing or mismatched.'
  if($script:iisCleanupActive){$script:iisCleanupDetail='root-app'}
  $app=$siteObj.Applications['/'];Need ($null -ne $app -and $app.Path -ceq '/' -and $app.ApplicationPoolName -ceq $pool) 'Owned root application/pool mismatch.'
  if($script:iisCleanupActive){$script:iisCleanupDetail='physical-root'}
  $dir=$app.VirtualDirectories['/']
  Need ($null -ne $dir -and $dir.Path -ceq '/' -and [IO.Path]::GetFullPath($dir.PhysicalPath).TrimEnd('\') -ieq [IO.Path]::GetFullPath($site).TrimEnd('\')) 'Owned site physical root mismatch.'
  if($script:iisCleanupActive){$script:iisCleanupDetail='binding'}
  $bindings=@($siteObj.Bindings|ForEach-Object{$_})
  Need ($bindings.Count -eq 1 -and $bindings[0].Protocol -ceq 'https' -and $bindings[0].BindingInformation -ceq "127.0.0.1:$($webPort):$hostName") 'Owned binding mismatch.'
  if($script:iisCleanupActive){$script:iisCleanupDetail='worker-limits'}
  $shutdown=[double]$poolObj.ProcessModel.ShutdownTimeLimit.TotalSeconds
  $startup=[double]$poolObj.ProcessModel.StartupTimeLimit.TotalSeconds
  Need ($shutdown -gt 0 -and $shutdown -le 110 -and $startup -gt 0 -and $startup -le 110) 'Owned worker shutdown/startup limit outside accepted bounds.'
  if($script:iisCleanupActive){$script:iisCleanupDetail='mwa-worker-ids'}
  $ids=@($manager.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}|ForEach-Object{[int]$_.ProcessId})
  Need (@($ids|Where-Object{$_ -le 0}).Count -eq 0 -and @($ids|Sort-Object -Unique).Count -eq $ids.Count) 'Invalid MWA worker identities.'
  return [pscustomobject]@{site=$siteObj.State.ToString();pool=$poolObj.State.ToString();shutdown=$shutdown;startup=$startup;ids=$ids}
 }finally{$manager.Dispose()}
}
function ReadExactOsProcess([int]$workerId){
 $cim=Get-CimInstance Win32_Process -Filter "ProcessId=$workerId" -ErrorAction Stop
 if($null -eq $cim){return $null}
 try{$proc=Get-Process -Id $workerId -ErrorAction Stop}catch{
  if($null -eq (Get-CimInstance Win32_Process -Filter "ProcessId=$workerId" -ErrorAction Stop)){return $null}
  throw
 }
 try{return [pscustomobject]@{proc=$proc;cim=$cim;ticks=$proc.StartTime.ToUniversalTime().Ticks}}catch{
  if($null -eq (Get-CimInstance Win32_Process -Filter "ProcessId=$workerId" -ErrorAction Stop)){return $null}
  throw
 }
}
function ReadVerifiedOwnedWorker([int]$workerId){
 if($script:iisCleanupActive){$script:iisCleanupDetail='worker-scope'}
 Need ($workerId -gt 0 -and $webSid) 'Owned worker identity scope unavailable.'
 if($script:iisCleanupActive){$script:iisCleanupDetail='worker-os-identity'}
 $os=ReadExactOsProcess $workerId
 if($null -eq $os){return $null}
 Need ($os.proc.ProcessName -ieq 'w3wp') 'Owned MWA worker OS name mismatch.'
 if($script:iisCleanupActive){$script:iisCleanupDetail='worker-sid'}
 $owner=Invoke-CimMethod -InputObject $os.cim -MethodName GetOwnerSid -ErrorAction Stop
 Need ($owner.ReturnValue -eq 0 -and $owner.Sid -ceq $webSid) 'Owned MWA worker SID mismatch.'
 return [pscustomobject]@{id=$workerId;ticks=$os.ticks}
}
function OneOwnedWorker{
 for($i=0;$i -lt 30;$i++){
  $state=ReadOwnedIisState
  Need ($state.site -ceq 'Started' -and $state.pool -ceq 'Started' -and @($state.ids).Count -le 1) 'Expected one started owned lab worker.'
  if(@($state.ids).Count -eq 1){
   $identity=ReadVerifiedOwnedWorker $state.ids[0]
   if($identity){
    $again=ReadOwnedIisState
    if($again.site -ceq 'Started' -and $again.pool -ceq 'Started' -and @($again.ids).Count -eq 1 -and $again.ids[0] -eq $identity.id){$confirmed=ReadVerifiedOwnedWorker $identity.id;if($confirmed -and $confirmed.ticks -eq $identity.ticks){return $confirmed}}
   }
  }
  Start-Sleep -Milliseconds 500
 }
 throw 'Expected exactly one verified MWA lab IIS worker.'
}
function TrackedOwnedWorkersExited($tracked){
 foreach($entry in $tracked.Values){
  $os=ReadExactOsProcess $entry.id
  if($null -eq $os){continue}
  # A reused PID is not the tracked old worker. Never kill any PID.
  if($os.ticks -eq $entry.ticks){return $false}
 }
 return $true
}
# SQL auth is confined to this disposable instance, no integrated auth after one initial bootstrap.
$script:clientPassword=$null;$script:webPassword=$null;$script:python=$null;$script:privateConfig=$null;$script:privateSecretLeafExpected=$false;$script:privateSecretLeafRemoved=$false
$script:clientLogin='ITExamLabClient';$script:webLogin='ITExamLabWeb'
function RandomLabPassword {
 $rng=[Security.Cryptography.RandomNumberGenerator]::Create();$bytes=New-Object byte[] 32
 try{$rng.GetBytes($bytes);$pw='Qa!9'+[BitConverter]::ToString($bytes).Replace('-','');Write-Host "::add-mask::$pw";return $pw}finally{$rng.Dispose();[Array]::Clear($bytes,0,$bytes.Length)}
}
function CreateSqlLogin($master,[string]$name,[string]$pw){
 Need ($name -cin @($script:clientLogin,$script:webLogin) -and $pw -cmatch '^Qa!9[A-F0-9]{64}$') 'Unexpected credential scope.'
 # No credentials in native process args, command output or error text. Password alphabet excludes SQL delimiters.
 try{Exec $master "CREATE LOGIN [$name] WITH PASSWORD=N'$pw', DEFAULT_DATABASE=[$db], CHECK_POLICY=ON, CHECK_EXPIRATION=OFF; DENY VIEW ANY DATABASE TO [$name];"}catch{throw 'Scoped SQL login creation failed; details suppressed.'}
}
function PythonProcess([string]$login,[string]$pw,[string[]]$values,[bool]$seed=$false){
 $script:detail='configure exact child process environment'
 Need ($login -cin @($script:clientLogin,$script:webLogin) -and $pw -cmatch '^Qa!9[A-F0-9]{64}$') 'Unapproved SQL client identity.'
 Need (@($values|Where-Object{$_ -match '["\r\n]'}).Count -eq 0) 'Ambiguous process argument refused.'
 $psi=New-Object System.Diagnostics.ProcessStartInfo
 $psi.FileName=$script:python;$psi.Arguments=($values|ForEach-Object{'"'+$_+'"'}) -join ' '
 $psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;$psi.WorkingDirectory=$repo
 $psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 # Minimal child environment. No CI token, GITHUB_ENV, cloud credentials or proxies.
 $psi.EnvironmentVariables.Clear()
 foreach($key in @('SystemRoot','WINDIR','ComSpec','TEMP','TMP','USERPROFILE','APPDATA','LOCALAPPDATA','PROGRAMDATA','ProgramFiles','ProgramFiles(x86)','SystemDrive','GITHUB_ACTIONS','RUNNER_ENVIRONMENT','LAB_RUNNER_ENV','RUNNER_OS','RUNNER_TEMP','GITHUB_SHA','GITHUB_REPOSITORY','GITHUB_REF','GITHUB_EVENT_NAME')){
  $v=[Environment]::GetEnvironmentVariable($key,'Process');if($v){$psi.EnvironmentVariables[$key]=$v}
 }
 $psi.EnvironmentVariables['PATH']=(Join-Path $env:WINDIR 'System32')+';'+$env:WINDIR+';'+(Split-Path $script:python -Parent)
 $psi.EnvironmentVariables['PYTHONDONTWRITEBYTECODE']='1';$psi.EnvironmentVariables['ITEXAM_CI_SQL_AUTH']='1'
 $psi.EnvironmentVariables['ITEXAM_CI_SQL_LOGIN']=$login;$psi.EnvironmentVariables['ITEXAM_CI_SQL_PASSWORD']=$pw
 $psi.EnvironmentVariables['ITEXAM_G1_RUNTIME_SHA']=[string]$lock.candidate.source_commit
 $psi.EnvironmentVariables['ITEXAM_G1_IDS_SHA256']=[string]$lock.schema.ids_sha256
 $psi.EnvironmentVariables['ITEXAM_G1_IDS_FILE']=Join-Path $pinnedRoot 'schema\migration-ids.txt'
 if($seed){Need ($login -ceq $script:clientLogin -and $env:LOADTEST_PASSWORD.Length -ge 12) 'Seed credential unavailable.';$psi.EnvironmentVariables['LOADTEST_PASSWORD']=$env:LOADTEST_PASSWORD}
 Need (-not $psi.Arguments.Contains($pw.Substring(4)) -and $psi.EnvironmentVariables['ITEXAM_CI_SQL_PASSWORD'] -ceq $pw -and $psi.EnvironmentVariables['ITEXAM_CI_SQL_LOGIN'] -ceq $login -and $psi.EnvironmentVariables['ITEXAM_CI_SQL_AUTH'] -ceq '1') 'Child credential scope mismatch.'
 foreach($forbidden in @('GITHUB_ENV','GITHUB_TOKEN','ACTIONS_RUNTIME_TOKEN','CI_G1_ARTIFACT_TOKEN','GOOGLE_APPLICATION_CREDENTIALS','K6_CLOUD_TOKEN','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){Need (-not $psi.EnvironmentVariables.ContainsKey($forbidden)) 'Forbidden inherited child variable.'}
 $script:detail='start scoped child with private environment'
 $child=$null
 try{
  $child=[System.Diagnostics.Process]::Start($psi)
  Need ($null -ne $child) 'Scoped Python process could not start.'
  $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
  if(-not $child.WaitForExit(120000)){try{$child.Kill()}catch{};throw 'Scoped Python process exceeded 120-second bound.'}
  $script:detail='scoped child completion/output'
  $out=$stdout.GetAwaiter().GetResult();$err=$stderr.GetAwaiter().GetResult()
  if($child.ExitCode -ne 0){
   $safe=$err.Trim()
   # Never emit arbitrary child stdout/stderr. Only exact fixed code/phase + SQLSTATE/native number.
   if($safe -cmatch '\ACI_GATE_FAIL code=(INVALID_ARGS|SQL_SCOPE|SCHEMA_COLUMNS|SCHEMA_TYPES|STAMP_COLLATION|MIGRATION_IDS|SQL_RESULT_SHAPE|ACTIVE_SESSION|PERSISTED_SESSION|DOING_ATTEMPT|ATTEMPT_COUNT|ANSWER_COUNT|ACK_REVISION|ACK_PAYLOAD|SQL_ERROR|UNEXPECTED) phase=(args|scope|schema_metadata|migration_ids|recycle_counts|ack_answer) sqlstate=([A-Z0-9]{5}|UNKNOWN) sqlnumber=(-?[0-9]{1,10}|UNKNOWN)\z'){
    Mark "Validated opaque gate diagnostic: $safe"
   }else{Mark "Scoped child exit=$($child.ExitCode); no validated opaque gate diagnostic."}
   throw 'Scoped SQL client process failed; sensitive output suppressed.'
  }
  Need (-not $out.Contains($pw.Substring(4)) -and
   (-not $script:fixturePassword -or -not $out.Contains($script:fixturePassword))) 'Unexpected credential in client output.'
  $script:detail='scoped child completed'
  return $out.Trim()
 }finally{if($child){$child.Dispose()};$psi.EnvironmentVariables.Clear()}
}
function SqlProof([string]$phase){
 foreach($login in @($script:clientLogin,$script:webLogin)){
  $pw=if($login -ceq $script:clientLogin){$script:clientPassword}else{$script:webPassword}
  $out=PythonProcess $login $pw @('-B',(Join-Path $repo 'loadtest\g1_route_ci_sql_proof.py'))
  $proof=$out|ConvertFrom-Json
  Need ($proof.result -ceq 'PASS' -and $proof.login -ceq $login -and $proof.catalog -ceq $db -and $proof.host -ceq '127.0.0.1' -and
        $proof.marker -ceq 'isolated-staging' -and $proof.runtimeSha -ceq $lock.candidate.source_commit -and
        $proof.nonAdmin -eq $true -and $proof.zeroExternalRows -eq $true -and
        $proof.migrationCount -eq @($lock.schema.migration_ids).Count -and $proof.migrationIdsMatch -eq $true -and $proof.appLock -eq $true) 'Scoped SQL proof mismatch.'
  $out|Set-Content -LiteralPath (Join-Path $report "$phase-$login-proof.json") -Encoding UTF8
  Mark "PASS $phase scoped $login exact migration manifest, source marker, non-admin, SQL applock and zero external rows."
 }
}
# Legacy System.Data.SqlClient requires canonical indexer keywords in PowerShell.
function BuildLabConnectionString([string]$pw){
 Need ($pw -cmatch '^Qa!9[A-F0-9]{64}$' -and $addr -ceq 'tcp:127.0.0.1,15433' -and $db -ceq 'ITExam_LoadTest_CI' -and $script:webLogin -ceq 'ITExamLabWeb') 'Unexpected private builder scope.'
 $cs=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
 try{
  $cs['Data Source']=$addr
  $cs['Initial Catalog']=$db
  $cs['Integrated Security']=$false
  $cs['User ID']=$script:webLogin
  $cs['Password']=$pw
  $cs['Encrypt']=$true
  $cs['TrustServerCertificate']=$true
  $cs['MultipleActiveResultSets']=$true
  $cs['Persist Security Info']=$false
  $cs['Connect Timeout']=8
  return $cs.PSBase.ConnectionString
 }finally{$cs['Password']=''}
}
function VerifyDummyBuilder{
 $dummy='Qa!9'+('A'*64)
 $verify=[System.Data.SqlClient.SqlConnectionStringBuilder]::new([string](BuildLabConnectionString $dummy))
 try{
  Need ($verify['Data Source'] -ceq 'tcp:127.0.0.1,15433' -and $verify['Initial Catalog'] -ceq 'ITExam_LoadTest_CI' -and $verify['Integrated Security'] -eq $false -and $verify['User ID'] -ceq 'ITExamLabWeb' -and $verify['Password'] -ceq $dummy -and $verify['Encrypt'] -eq $true -and $verify['TrustServerCertificate'] -eq $true -and $verify['MultipleActiveResultSets'] -eq $true -and $verify['Persist Security Info'] -eq $false -and $verify['Connect Timeout'] -eq 8) 'Dummy builder roundtrip mismatch.'
 }finally{$verify['Password']='';$dummy=$null}
 Mark 'PASS in-memory dummy canonical legacy SQL builder roundtrip before any lab setup.'
}
function PrivateWebConfig {
 $script:detail='ACL directory grant and SID construction'
 $path=Join-Path $site 'App_Data\ITExamConfig'
 Need (Test-Path -LiteralPath $path -PathType Container) 'Missing private config directory.'
 $identity="IIS APPPOOL\$pool"
 Native 'icacls.exe' @($site,'/grant',($identity+':(OI)(CI)RX'),'/T','/Q')|Out-Null
 Native 'icacls.exe' @((Join-Path $site 'App_Data'),'/grant',($identity+':(OI)(CI)M'),'/T','/Q')|Out-Null
 # Remove inherited rights BEFORE writing any secret; only current runner, local SYSTEM/Admins and IIS pool reader.
 $acl=Get-Acl -LiteralPath $path;$acl.SetAccessRuleProtection($true,$false)
 foreach($rule in @($acl.Access)){$acl.RemoveAccessRuleAll($rule)}
 $current=[Security.Principal.WindowsIdentity]::GetCurrent().User
 $allowed=@($current,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
 $webSid=([Security.Principal.NTAccount]::new($identity)).Translate([Security.Principal.SecurityIdentifier])
 foreach($sid in $allowed){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
 $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($webSid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
 Set-Acl -LiteralPath $path -AclObject $acl
 $verifiedAcl=Get-Acl -LiteralPath $path;$allowedIds=@($allowed|ForEach-Object{$_.Value})+@($webSid.Value)
 Need $verifiedAcl.AreAccessRulesProtected 'Private directory inherited permissions not disabled.'
 foreach($rule in $verifiedAcl.Access){Need ($rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -cin $allowedIds) 'Unexpected private directory identity.'}
 Mark 'PASS protected private configuration directory ACL; no credential written yet.'
 $script:detail='canonical web connection string XML'
 # Existing integrated-only file may have explicit ACL; remove it, then create a file inheriting protected parent.
 $script:privateConfig=Join-Path $path 'connectionStrings.config';$script:privateSecretLeafExpected=$true
 Remove-Item -LiteralPath $script:privateConfig -Force
 $connectionString=BuildLabConnectionString $script:webPassword
 try{
  $doc=New-Object Xml.XmlDocument;$root=$doc.CreateElement('connectionStrings');[void]$doc.AppendChild($root)
  [void]$root.AppendChild($doc.CreateElement('clear'));$add=$doc.CreateElement('add');$add.SetAttribute('name','ItExamDbConnection');$add.SetAttribute('providerName','System.Data.SqlClient');$add.SetAttribute('connectionString',$connectionString);[void]$root.AppendChild($add)
  $doc.Save($script:privateConfig)
 }finally{$connectionString=$null;$doc=$null;$root=$null;$add=$null}
 $script:detail='verify private credential file ACL'
 foreach($rule in (Get-Acl -LiteralPath $script:privateConfig).Access){
  $sid=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
  Need ($sid -cin $allowedIds) 'Unexpected identity on private SQL configuration.'
 }
 Mark 'PASS private SQL configuration file ACL; credential never reported.'
 $script:detail='private configuration completed'
 return $webSid.Value
}
# Fail before expensive setup if any script function is hidden by a PowerShell alias
# or resolves ambiguously; no global alias modifications.
function Assert-ITExamLabFunctionResolution([string]$phase){
 $tokens=$null;$parseErrors=$null
 $ast=[System.Management.Automation.Language.Parser]::ParseFile($PSCommandPath,[ref]$tokens,[ref]$parseErrors)
 if($parseErrors -and $parseErrors.Count -ne 0){throw 'Lab function resolution: script parse failed.'}
 $names=@($ast.FindAll({param($node)$node -is [System.Management.Automation.Language.FunctionDefinitionAst]},$true)|ForEach-Object{$_.Name})
 if($names.Count -eq 0 -or @($names|Sort-Object -Unique).Count -ne $names.Count){throw 'Lab function resolution: duplicate or absent function definitions.'}
 $lower=@()
 foreach($name in $names){
  $selected=@(Get-Command -Name $name -ErrorAction Stop)
  $all=@(Get-Command -Name $name -All -ErrorAction Stop)
  if($selected.Count -ne 1 -or $selected[0].CommandType -ne [System.Management.Automation.CommandTypes]::Function -or $selected[0].ScriptBlock.File -ine $PSCommandPath -or @($all|Where-Object{$_.CommandType -eq [System.Management.Automation.CommandTypes]::Alias}).Count -ne 0 -or @($all|Where-Object{$_.CommandType -eq [System.Management.Automation.CommandTypes]::Function}).Count -ne 1){Write-Host "FAIL $phase custom function resolution conflict: $name";throw 'Lab function resolution conflict.'}
  # Lower-priority executable/cmdlet names are harmless only when the selected command
  # is verified to be the exact function in this script; report any such name collision.
  if($all.Count -gt 1){$lower+=@($name)}
 }
 foreach($name in $lower){Mark "INFO $phase function $name resolves locally above lower-precedence commands."}
 Mark "PASS $phase custom function dispatch: $($names.Count) unique functions; no aliases or ambiguous function resolution."
}
# Only generated disposable site config. After scoped marker and exact G1+ IDs proof,
# disable EF Code First runtime initialization; never grant CREATE/VIEW ANY DATABASE.
function SetVerifiedExistingSchemaConfig{
 $script:detail='verify owned stopped site config'
 Need ($script:createdPool -and -not $script:createdSite -and $pool -ceq 'ITExamLoadLab' -and (Get-WebAppPoolState -Name $pool).Value -eq 'Stopped' -and -not (Test-Path "IIS:\Sites\$pool")) 'Owned pool/site must remain stopped/absent.'
 Need ((Resolve-Path $site).Path -ieq (Join-Path $lab 'site')) 'Generated site path mismatch.'
 $path=Join-Path $site 'Web.config'
 [xml]$web=Get-Content -LiteralPath $path -Raw
 $ef=$web.SelectSingleNode('/configuration/entityFramework')
 $provider=$web.SelectSingleNode('/configuration/entityFramework/providers/provider[@invariantName="System.Data.SqlClient"]')
 $session=$web.SelectSingleNode('/configuration/system.web/sessionState')
 $sqlSession=$web.SelectSingleNode('/configuration/system.web/sessionState/providers/add[@name="SqlSessionStateProviderAsync"]')
 Need ($ef -and $provider -and $provider.GetAttribute('type') -ceq 'System.Data.Entity.SqlServer.SqlProviderServices, EntityFramework.SqlServer' -and $session -and $session.GetAttribute('mode') -ceq 'Custom' -and $session.GetAttribute('customProvider') -ceq 'SqlSessionStateProviderAsync' -and $sqlSession -and $sqlSession.GetAttribute('connectionStringName') -ceq 'ItExamDbConnection' -and $sqlSession.GetAttribute('UseInMemoryTable') -ceq 'false') 'Unexpected EF or SQL session provider.'
 Need ($web.SelectNodes('/configuration/entityFramework/contexts').Count -eq 0) 'Unexpected existing EF context initialization setting.'
 $beforeProvider=$provider.OuterXml;$beforeSession=$session.OuterXml
 $contexts=$web.CreateElement('contexts');$context=$web.CreateElement('context')
 $context.SetAttribute('type','itexam_v2.Data.ItExamDbContext, itexam-v2');$context.SetAttribute('disableDatabaseInitialization','true')
 [void]$contexts.AppendChild($context);[void]$ef.PrependChild($contexts)
 $web.Save($path)
 [xml]$verified=Get-Content -LiteralPath $path -Raw
 $exact=$verified.SelectNodes('/configuration/entityFramework/contexts/context')
 Need ($exact.Count -eq 1 -and $exact[0].Attributes.Count -eq 2 -and $exact[0].GetAttribute('type') -ceq 'itexam_v2.Data.ItExamDbContext, itexam-v2' -and $exact[0].GetAttribute('disableDatabaseInitialization') -ceq 'true' -and $exact[0].ChildNodes.Count -eq 0 -and $verified.SelectSingleNode('/configuration/entityFramework/providers/provider[@invariantName="System.Data.SqlClient"]').OuterXml -ceq $beforeProvider -and $verified.SelectSingleNode('/configuration/system.web/sessionState').OuterXml -ceq $beforeSession) 'Generated context pin or unchanged session/provider verification failed.'
 $hash=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
 Mark "PASS generated site-only exact existing-schema initializer off, SQL session/provider unchanged; Web.config SHA256=$hash."
 return $hash
}

function Copy-ITExamVerifiedCandidateOverlay{
 $runtime=Join-Path $pinnedRoot 'runtime';$payload=Join-Path $runtime 'site-overlay';$manifest=Join-Path $runtime 'manifest.json'
 Need ((Test-Path -LiteralPath $manifest -PathType Leaf) -and (Test-Path -LiteralPath $payload -PathType Container) -and
  @(Get-ChildItem -LiteralPath $runtime -Force).Count -eq 2 -and
  (Get-Item -LiteralPath $manifest).Length -eq [long]$lock.runtime.manifest_bytes -and
  (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.runtime.manifest_sha256) 'Pinned runtime staging mismatch.'
 $parsed=Get-Content -LiteralPath $manifest -Raw -Encoding UTF8|ConvertFrom-Json
 Need ($parsed.source_commit -ceq $lock.candidate.source_commit -and $parsed.source_tree_verified_baseline -ceq $lock.candidate.source_commit -and
  [string]$parsed.run_id -ceq [string]$lock.candidate.run_id -and [string]$parsed.run_attempt -ceq [string]$lock.candidate.run_attempt -and
  $parsed.overlay_file_count -eq [int]$lock.runtime.overlay_count -and @($parsed.files).Count -eq [int]$lock.runtime.files_count) 'Pinned runtime manifest provenance mismatch.'
 $records=@($parsed.files|Where-Object{$_.path -clike 'site-overlay/*'})
 Need ($records.Count -eq [int]$lock.runtime.overlay_count -and @($records.path|Sort-Object -Unique).Count -eq $records.Count -and
  @(Get-ChildItem -LiteralPath $payload -Recurse -File -Force).Count -eq $records.Count -and
  @(Get-ChildItem -LiteralPath $payload -Recurse -Force|Where-Object{$_.Attributes -band [IO.FileAttributes]::ReparsePoint}).Count -eq 0 -and
  @(Get-ChildItem -LiteralPath $site -Force).Count -eq 0) 'Pinned runtime/site set or link mismatch.'
 foreach($record in $records){
  Assert-ITExamG1OverlayPath ([string]$record.path)
  $relative=([string]$record.path).Substring('site-overlay/'.Length).Replace('/','\')
  $source=Join-Path $payload $relative;$target=Join-Path $site $relative
  Need ((Test-Path -LiteralPath $source -PathType Leaf) -and (Get-Item -LiteralPath $source).Length -eq [long]$record.bytes -and
    (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $record.sha256 -and
    -not (Test-Path -LiteralPath $target)) 'Pinned runtime file/destination mismatch.'
  New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force|Out-Null
  Copy-Item -LiteralPath $source -Destination $target
  Need ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $record.sha256) 'Copied runtime hash mismatch.'
 }
 $supp=Join-Path $pinnedRoot 'supplements'
 foreach($record in @($lock.supplements)){
  $relative=([string]$record.path).Replace('/','\');$source=Join-Path $supp $relative;$target=Join-Path $site $relative
  Need ((Test-Path -LiteralPath $source -PathType Leaf) -and (Get-Item -LiteralPath $source).Length -eq [long]$record.bytes -and
    (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $record.sha256 -and
    -not (Test-Path -LiteralPath $target)) 'Pinned supplementary source mismatch.'
  New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force|Out-Null
  Copy-Item -LiteralPath $source -Destination $target
  Need ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $record.sha256) 'Copied supplementary hash mismatch.'
 }
 Need (@(Get-ChildItem -LiteralPath $site -Recurse -File -Force).Count -eq ([int]$lock.runtime.overlay_count+3)) 'Exact live site file set mismatch.'
 Assert-ITExamCandidateDll
 Mark 'PASS exact overlay and three source config/static blobs copied from pinned materialization only; no checkout runtime.'
}
function Assert-ITExamCandidateDll{
 $dll=Join-Path $site 'bin\itexam-v2.dll'
 Need ((Test-Path -LiteralPath $dll -PathType Leaf) -and (Get-Item -LiteralPath $dll).Length -eq [long]$lock.runtime.dll_bytes -and
   (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.runtime.dll_sha256) 'Pinned live integrated DLL mismatch.'
}
function Cleanup-ITExamG1Step([string]$name,[scriptblock]$action){
 try{& $action;Mark ('PASS cleanup '+$name);return $true}
 catch{$script:cleanupFailures.Add($name);Mark ('FAIL cleanup '+$name+'; details suppressed.');return $false}
}
# Pure cleanup policy is also evaluated by offline tests; no live resources there.
function Assert-ITExamG1CleanupRelease([bool]$iisGone,[bool]$sqlStopped){
 if(-not $iisGone -or -not $sqlStopped){throw 'Retain owned isolation and supporting files until exact worker/site/pool removal and SQL stop are verified.'}
}
function Get-ITExamG1TrackedWorkerKey($worker){
 if($null -eq $worker -or [int]$worker.id -le 0 -or [long]$worker.ticks -le 0){throw 'Invalid tracked worker identity.'}
 return ('{0}:{1}' -f [int]$worker.id,[long]$worker.ticks)
}
# Pure invariant: same exact owned site (validated afresh by ReadOwnedIisState),
# same shutdown/startup bounds; intermediate pool state may be stopping but
# only Stopped + fresh zero MWA + tracked OS exit permits site removal.
function Assert-ITExamG1DrainSnapshot($initial,$current,[string]$expectedSite){
 Need ($null -ne $initial -and $null -ne $current -and $expectedSite -cin @('Started','Stopped') -and
       $current.site -ceq $expectedSite -and $current.shutdown -eq $initial.shutdown -and
       $current.startup -eq $initial.startup) 'Owned site or worker limits changed during stop.'
}
function Test-ITExamG1DrainComplete($snapshot,$tracked){
 return ($snapshot.pool -ceq 'Stopped' -and @($snapshot.ids).Count -eq 0 -and (TrackedOwnedWorkersExited $tracked))
}
function Assert-ITExamG1SiteStopTransition($initial,$current,$tracked){
 Need ($null -ne $initial -and $null -ne $current -and $current.site -cin @('Started','Stopping','Stopped') -and
       $current.shutdown -eq $initial.shutdown -and $current.startup -eq $initial.startup -and
       (Test-ITExamG1DrainComplete $current $tracked)) 'Owned site/pool or tracked OS worker stop unverified.'
}
function Remove-ITExamG1OwnedIis{
 $script:iisCleanupActive=$true
 $script:iisCleanupStage='track-original';$script:iisCleanupDetail='none'
 try{
  $tracked=@{}
  if($runtimeWorker){$tracked[(Get-ITExamG1TrackedWorkerKey $runtimeWorker)]=$runtimeWorker}
  if($script:createdSite){
   $script:iisCleanupStage='initial-owned-site'
   $initial=ReadOwnedIisState
   Need ($initial.site -cin @('Started','Stopped') -and $initial.pool -cin @('Started','Stopped')) 'Refuse unexpected initial IIS state.'
   $script:iisCleanupStage='initial-workers'
   foreach($id in @($initial.ids)){
    $worker=ReadVerifiedOwnedWorker $id
    if($worker){$tracked[(Get-ITExamG1TrackedWorkerKey $worker)]=$worker}
   }
   # Phase1 proven pool-first drain: keep exact site state/binding/limits and
   # non-loopback egress block; stop the pool before stopping the site.
   $script:iisCleanupStage='stop-pool';$script:iisCleanupDetail='none'
   if($initial.pool -ceq 'Started'){Stop-WebAppPool -Name $pool -ErrorAction Stop}
   $deadline=[DateTime]::UtcNow.AddSeconds([Math]::Ceiling($initial.shutdown)+5)
   $drained=$false
   do{
    $script:iisCleanupStage='pool-drain-snapshot'
    $after=ReadOwnedIisState
    $script:iisCleanupDetail='same-site-limits'
    Assert-ITExamG1DrainSnapshot $initial $after $initial.site
    $script:iisCleanupStage='pool-drain-workers'
    foreach($id in @($after.ids)){
     $worker=ReadVerifiedOwnedWorker $id
     if($worker){$tracked[(Get-ITExamG1TrackedWorkerKey $worker)]=$worker}
    }
    $script:iisCleanupStage='pool-drain-proof';$script:iisCleanupDetail='tracked-os-exit'
    if(Test-ITExamG1DrainComplete $after $tracked){$drained=$true;break}
    Start-Sleep -Milliseconds 500
   }while([DateTime]::UtcNow -lt $deadline)
   Need $drained 'Owned pool shutdown/drain did not converge within verified limit.'
   $script:iisCleanupStage='pre-site-stop'
   $beforeSiteStop=ReadOwnedIisState
   $script:iisCleanupDetail='tracked-os-exit'
   Assert-ITExamG1DrainSnapshot $initial $beforeSiteStop $initial.site
   Need (Test-ITExamG1DrainComplete $beforeSiteStop $tracked) 'Owned pool drain not reverified before site stop.'
   $script:iisCleanupStage='stop-site';$script:iisCleanupDetail='none'
   if($beforeSiteStop.site -ceq 'Started'){Stop-WebSite -Name $pool -ErrorAction Stop}
   # Stop-WebSite may expose a transitional state. Poll only within the
   # original pool deadline, never restart it or extend the ownership budget.
   # Every sample must still prove stopped pool + zero MWA + tracked OS exit.
   $siteStopped=$false
   do{
    $script:iisCleanupStage='pre-site-removal'
    $beforeRemove=ReadOwnedIisState
    $script:iisCleanupDetail='tracked-os-exit'
    Assert-ITExamG1SiteStopTransition $initial $beforeRemove $tracked
    if($beforeRemove.site -ceq 'Stopped'){$siteStopped=$true;break}
    if([DateTime]::UtcNow -ge $deadline){break}
    Start-Sleep -Milliseconds 500
   }while([DateTime]::UtcNow -le $deadline)
   Need $siteStopped 'Owned site stop not verified within original shutdown budget.'
   $script:iisCleanupStage='remove-site';$script:iisCleanupDetail='none'
   Remove-WebSite -Name $pool -ErrorAction Stop
   $script:createdSite=$false
  }
  if($script:createdPool){
   # For partial startup and after verified site removal, exact own pool,
   # no site, zero fresh MWA workers, and tracked OS exits are mandatory.
   $script:iisCleanupStage='pre-pool-removal';$script:iisCleanupDetail='mwa-open'
   $manager=[Microsoft.Web.Administration.ServerManager]::new()
   try{
    $owned=$manager.ApplicationPools[$pool];$script:iisCleanupDetail='site-pool-identity'
    Need ($null -ne $owned -and $owned.Name -ceq $pool -and $null -eq $manager.Sites[$pool]) 'Owned pool/site absence identity unverified.'
    $ids=@($manager.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}|ForEach-Object{[int]$_.ProcessId})
    $script:iisCleanupDetail='tracked-os-exit'
    Need ($ids.Count -eq 0 -and (TrackedOwnedWorkersExited $tracked)) 'Incomplete owned pool still has a worker; retain isolation.'
   }finally{$manager.Dispose()}
   if((Get-WebAppPoolState -Name $pool -ErrorAction Stop).Value -eq 'Started'){
    $script:iisCleanupStage='partial-stop-pool';$script:iisCleanupDetail='none'
    Stop-WebAppPool -Name $pool -ErrorAction Stop
   }
   $script:iisCleanupStage='partial-pool-proof';$script:iisCleanupDetail='mwa-open'
   $manager=[Microsoft.Web.Administration.ServerManager]::new()
   try{
    $owned=$manager.ApplicationPools[$pool];$script:iisCleanupDetail='site-pool-identity'
    Need ($null -ne $owned -and $owned.Name -ceq $pool -and $owned.State.ToString() -ceq 'Stopped' -and
          $null -eq $manager.Sites[$pool] -and @($manager.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}).Count -eq 0 -and
          (TrackedOwnedWorkersExited $tracked)) 'Owned pool stop or worker proof not reverified.'
   }finally{$manager.Dispose()}
   $script:iisCleanupStage='remove-pool';$script:iisCleanupDetail='none'
   Remove-WebAppPool -Name $pool -ErrorAction Stop
   $script:createdPool=$false
  }
  $script:iisCleanupStage='final-absence';$script:iisCleanupDetail='mwa-open'
  if(Get-Module WebAdministration){
   $manager=[Microsoft.Web.Administration.ServerManager]::new()
   try{
    $script:iisCleanupDetail='tracked-os-exit'
    Need ($null -eq $manager.Sites[$pool] -and $null -eq $manager.ApplicationPools[$pool] -and
          @($manager.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}).Count -eq 0 -and
          (TrackedOwnedWorkersExited $tracked)) 'Owned IIS objects/workers remained after removal.'
   }finally{$manager.Dispose()}
  }else{Need (-not $script:createdSite -and -not $script:createdPool -and $tracked.Count -eq 0) 'IIS cleanup identity unavailable.'}
  $script:iisCleanupStage='complete';$script:iisCleanupDetail='none'
 }catch{
  # All values fixed at source; do not print exceptions, paths, IDs, SID or PID.
  Mark ('FAIL IIS teardown substage='+$script:iisCleanupStage+' detail='+$script:iisCleanupDetail)
  throw 'Owned IIS teardown failed closed; details suppressed.'
 }finally{$script:iisCleanupActive=$false}
}
# Ownership proof for the exact freshly installed SQL service. A service name
# alone is never sufficient to authorize registry/service mutations.
function Read-ITExamG1OwnedSqlState{
 Need ($script:createdSql -and $script:sqlInstallAttempted -and $instance -ceq 'MSSQL16.SQLEXPRESS' -and $service -ceq 'MSSQL$SQLEXPRESS') 'Owned SQL creation/identity flags unverified.'
 $reg=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL' -ErrorAction Stop).SQLEXPRESS
 Need ($reg -ceq $instance) 'Owned SQL registry identity mismatch.'
 $services=@(Get-CimInstance Win32_Service -Filter 'Name=''MSSQL$SQLEXPRESS''' -ErrorAction Stop)
 Need ($services.Count -eq 1 -and $services[0].Name -ceq $service) 'Owned SQL service missing or mismatched.'
 $svc=$services[0]
 $exe=Join-Path $env:ProgramFiles 'Microsoft SQL Server\MSSQL16.SQLEXPRESS\MSSQL\Binn\sqlservr.exe'
 $file=Get-Item -LiteralPath $exe -ErrorAction Stop
 Need (-not $file.PSIsContainer -and -not ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $file.FullName -ieq $exe) 'Owned SQL executable missing or linked.'
 $quoted='"'+$exe+'" -sSQLEXPRESS';$plain=$exe+' -sSQLEXPRESS'
 Need ($svc.PathName -ieq $quoted -or $svc.PathName -ieq $plain) 'Owned SQL service image/instance arguments mismatch.'
 $pidValue=[int]$svc.ProcessId;$ticks=0L
 if($svc.State -ceq 'Running'){
  Need ($pidValue -gt 0) 'Owned running SQL service PID missing.'
  $os=ReadExactOsProcess $pidValue
  Need ($null -ne $os -and $os.proc.ProcessName -ieq 'sqlservr' -and $os.proc.Path -ieq $exe -and [long]$os.ticks -gt 0) 'Owned SQL service process identity mismatch.'
  $ticks=[long]$os.ticks
  $again=@(Get-CimInstance Win32_Service -Filter 'Name=''MSSQL$SQLEXPRESS''' -ErrorAction Stop)
  Need ($again.Count -eq 1 -and $again[0].Name -ceq $svc.Name -and $again[0].State -ceq 'Running' -and [int]$again[0].ProcessId -eq $pidValue -and $again[0].PathName -ceq $svc.PathName) 'SQL service changed during process verification.'
 }else{Need ($svc.State -ceq 'Stopped' -and $pidValue -eq 0) 'Owned SQL service transitional or inconsistent state.'}
 return [pscustomobject]@{instance=$reg;name=[string]$svc.Name;image=[string]$svc.PathName;exe=$exe;state=[string]$svc.State;id=$pidValue;ticks=$ticks}
}
# Pure comparison tested offline; only an intentional verified service restart
# may capture a new running PID/start identity.
function Assert-ITExamG1SqlStateIdentity($expected,$actual){
 Need ($null -ne $expected -and $null -ne $actual -and $expected.instance -ceq 'MSSQL16.SQLEXPRESS' -and $actual.instance -ceq $expected.instance -and
       $expected.name -ceq 'MSSQL$SQLEXPRESS' -and $actual.name -ceq $expected.name -and
       -not [string]::IsNullOrEmpty($expected.image) -and $actual.image -ceq $expected.image -and
       -not [string]::IsNullOrEmpty($expected.exe) -and $actual.exe -ieq $expected.exe) 'Owned SQL service/registry image identity changed.'
 Need (($expected.state -ceq 'Running' -and [int]$expected.id -gt 0 -and [long]$expected.ticks -gt 0) -or
       ($expected.state -ceq 'Stopped' -and [int]$expected.id -eq 0 -and [long]$expected.ticks -eq 0)) 'Recorded SQL ownership state invalid.'
 if($actual.state -ceq 'Running'){
  Need ($expected.state -ceq 'Running' -and [int]$actual.id -eq [int]$expected.id -and [long]$actual.ticks -eq [long]$expected.ticks) 'Owned SQL PID/start identity changed.'
 }else{Need ($actual.state -ceq 'Stopped' -and [int]$actual.id -eq 0 -and [long]$actual.ticks -eq 0) 'Owned SQL service stop identity invalid.'}
}
function Save-ITExamG1OwnedSqlState{
 $state=Read-ITExamG1OwnedSqlState
 if($script:ownedSqlState){
  Need ($state.instance -ceq $script:ownedSqlState.instance -and $state.name -ceq $script:ownedSqlState.name -and
        $state.image -ceq $script:ownedSqlState.image -and $state.exe -ieq $script:ownedSqlState.exe) 'Owned SQL restart changed service identity.'
  if($script:ownedSqlState.state -ceq 'Running'){
   $old=ReadExactOsProcess $script:ownedSqlState.id
   Need ($null -eq $old -or [long]$old.ticks -ne [long]$script:ownedSqlState.ticks) 'Prior SQL process survived reviewed restart.'
  }
 }
 $script:ownedSqlState=$state
}
function Confirm-ITExamG1OwnedSqlState{
 $state=Read-ITExamG1OwnedSqlState
 Assert-ITExamG1SqlStateIdentity $script:ownedSqlState $state
 if($state.state -ceq 'Stopped' -and $script:ownedSqlState.state -ceq 'Running'){
  $old=ReadExactOsProcess $script:ownedSqlState.id
  Need ($null -eq $old -or [long]$old.ticks -ne [long]$script:ownedSqlState.ticks) 'Previously owned SQL service process still exists.'
 }
 return $state
}
function Test-ITExamG1OwnedSqlStopped{
 if(-not $script:sqlInstallAttempted){return $true}
 if(-not $script:createdSql){
  $unowned=Get-CimInstance Win32_Service -Filter 'Name=''MSSQL$SQLEXPRESS''' -ErrorAction Stop
  $reg=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL' -ErrorAction SilentlyContinue).SQLEXPRESS
  return ($null -eq $unowned -and [string]::IsNullOrEmpty([string]$reg))
 }
 $state=Confirm-ITExamG1OwnedSqlState
 return ($state.state -ceq 'Stopped' -and [int]$state.id -eq 0)
}
# Separate teardown-only credential on the exact owned disposable SQL Express
# instance. Never pass this credential to Python, k6, IIS config, or environment.
function ConnCleanup([string]$catalog){
 Need ($script:createdSql -and $instance -ceq 'MSSQL16.SQLEXPRESS' -and $service -ceq 'MSSQL$SQLEXPRESS' -and
       $addr -ceq 'tcp:127.0.0.1,15433' -and $catalog -cin @('master','msdb',$db) -and
       $script:cleanupPassword -cmatch '^Qa!9[A-F0-9]{64}$') 'Unapproved cleanup SQL identity.'
 $b=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
 $b['Data Source']=$addr;$b['Initial Catalog']=$catalog;$b['Integrated Security']=$false
 $b['User ID']='ITExamLabCleanup';$b['Password']=$script:cleanupPassword;$b['Encrypt']=$true
 $b['TrustServerCertificate']=$true;$b['Persist Security Info']=$false;$b['Pooling']=$false;$b['Connect Timeout']=8
 try{return [System.Data.SqlClient.SqlConnection]::new($b.ConnectionString)}finally{$b['Password']=''}
}
# Pure policy assertions also tested offline with synthetic proof rows.
function Assert-ITExamG1CleanupFields($row,[string[]]$fields){
 foreach($name in $fields){Need ($null -ne $row.$name -and $row.$name -isnot [DBNull]) 'Missing cleanup proof field.'}
}
function Assert-ITExamG1CleanupServerRow($row){
 Assert-ITExamG1CleanupFields $row @('OriginalLogin','ServerLogin','AuthScheme','Sysadmin','ControlServer','AlterDatabase','AlterLogin','ViewDb','ModelAccess','OtherDb','DisabledSa','ControlMaster','ServerRoles','OtherDirectGrants')
 Need ($row.OriginalLogin -ceq 'ITExamLabCleanup' -and $row.ServerLogin -ceq 'ITExamLabCleanup' -and $row.AuthScheme -ceq 'SQL' -and
  [int]$row.Sysadmin -eq 0 -and [int]$row.ControlServer -eq 0 -and [int]$row.AlterDatabase -eq 0 -and [int]$row.AlterLogin -eq 1 -and
  [int]$row.ViewDb -eq 1 -and [int]$row.ModelAccess -eq 0 -and [int]$row.OtherDb -eq 0 -and [int]$row.DisabledSa -eq 1 -and
  [int]$row.ControlMaster -eq 0 -and [int]$row.ServerRoles -eq 0 -and [int]$row.OtherDirectGrants -eq 0) 'Cleanup server permissions or exact fresh catalog inventory mismatch.'
}
function Assert-ITExamG1CleanupMarkedRow($row,[string]$approvedSha){
 Assert-ITExamG1CleanupFields $row @('UserIdentity','ControlMarkedDb','DbOwner','DdlAdmin','DbRoles','OtherDbGrants','Marker','SourceSha')
 Need ($row.UserIdentity -ceq 'ITExamLabCleanup' -and [int]$row.ControlMarkedDb -eq 1 -and
  [int]$row.DbOwner -eq 0 -and [int]$row.DdlAdmin -eq 0 -and [int]$row.DbRoles -eq 0 -and [int]$row.OtherDbGrants -eq 0 -and $row.Marker -ceq 'isolated-staging' -and
  $row.SourceSha -ceq $approvedSha) 'Cleanup must have CONTROL only exact marked catalog, with no role membership.'
}
function Assert-ITExamG1CleanupMsdbRow($row){
 Assert-ITExamG1CleanupFields $row @('UserIdentity','AlterUsers','ControlMsdb','DbOwner','DdlAdmin','DbRoles','OtherDbGrants')
 Need ($row.UserIdentity -ceq 'ITExamLabCleanup' -and [int]$row.AlterUsers -eq 1 -and [int]$row.ControlMsdb -eq 0 -and [int]$row.DbOwner -eq 0 -and [int]$row.DdlAdmin -eq 0 -and [int]$row.DbRoles -eq 0 -and [int]$row.OtherDbGrants -eq 0) 'Cleanup msdb permissions broader or narrower than reviewed.'
}
function VerifyCleanupPrincipal($c,[string]$phase){
 Need ($phase -cin @('pre-block','post-block','post-boot','teardown')) 'Unexpected cleanup proof phase.'
 $c.ChangeDatabase('master');[void](Scope $c 'master')
 $v=Query $c @'
SELECT ORIGINAL_LOGIN() AS OriginalLogin,SUSER_SNAME() AS ServerLogin,
CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme')) AS AuthScheme,
IS_SRVROLEMEMBER('sysadmin') AS Sysadmin,
HAS_PERMS_BY_NAME(NULL,NULL,'CONTROL SERVER') AS ControlServer,
HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY DATABASE') AS AlterDatabase,
HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY LOGIN') AS AlterLogin,
HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DATABASE') AS ViewDb,
HAS_DBACCESS(N'model') AS ModelAccess,
HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL') AS ControlMaster,
(SELECT COUNT(*) FROM sys.databases WHERE database_id>4 AND name<>N'ITExam_LoadTest_CI') AS OtherDb,
(SELECT COUNT(*) FROM sys.sql_logins WHERE sid=0x01 AND name=N'sa' AND is_disabled=1) AS DisabledSa,
(SELECT COUNT(*) FROM sys.server_role_members WHERE member_principal_id=SUSER_ID()) AS ServerRoles,
(SELECT COUNT(*) FROM sys.server_permissions WHERE grantee_principal_id=SUSER_ID() AND (permission_name NOT IN(N'CONNECT SQL',N'ALTER ANY LOGIN') OR state_desc<>N'GRANT')) AS OtherDirectGrants
'@
 Need ($v.Rows.Count -eq 1) 'Cleanup identity proof missing.'
 $row=$v.Rows[0]
 Assert-ITExamG1CleanupServerRow $row
 $c.ChangeDatabase($db);[void](Scope $c $db)
 $v=Query $c @'
SELECT USER_NAME() AS UserIdentity,
HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL') AS ControlMarkedDb,
IS_MEMBER('db_owner') AS DbOwner,IS_MEMBER('db_ddladmin') AS DdlAdmin,
(SELECT COUNT(*) FROM sys.database_role_members WHERE member_principal_id=USER_ID()) AS DbRoles,
(SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND (permission_name NOT IN(N'CONNECT',N'CONTROL') OR state_desc<>N'GRANT')) AS OtherDbGrants,
CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest')) AS Marker,
CONVERT(nvarchar(128),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha')) AS SourceSha
'@
 Need ($v.Rows.Count -eq 1) 'Cleanup marked DB proof missing.'
 $row=$v.Rows[0]
 Assert-ITExamG1CleanupMarkedRow $row $lock.candidate.source_commit
 $history=Query $c "SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration' ORDER BY MigrationId"
 Assert-ITExamG1SameIds @($history.Rows|ForEach-Object{[string]$_.MigrationId}) $lock.schema.migration_ids
 $c.ChangeDatabase('msdb');[void](Scope $c 'msdb')
 $v=Query $c @'
SELECT USER_NAME() AS UserIdentity,
HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','ALTER ANY USER') AS AlterUsers,
HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL') AS ControlMsdb,
IS_MEMBER('db_owner') AS DbOwner,IS_MEMBER('db_ddladmin') AS DdlAdmin,
(SELECT COUNT(*) FROM sys.database_role_members WHERE member_principal_id=USER_ID()) AS DbRoles,
(SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND (permission_name NOT IN(N'CONNECT',N'ALTER ANY USER') OR state_desc<>N'GRANT')) AS OtherDbGrants
'@
 Need ($v.Rows.Count -eq 1) 'Cleanup msdb permission proof missing.'
 $row=$v.Rows[0]
 Assert-ITExamG1CleanupMsdbRow $row
 $c.ChangeDatabase('master');[void](Scope $c 'master')
 Mark ('PASS '+$phase+' teardown-only SQL auth exact fresh instance/pinned migration marker, minimum reviewed grants, no server admin or other user DB, sa disabled.')
}
function SqlCleanupProof([string]$phase){
 $c=ConnCleanup 'master'
 try{$c.Open();VerifyCleanupPrincipal $c $phase}finally{$c.Dispose()}
}
function Get-ITExamG1SafeSqlNumber($record){
 $cursor=$record.Exception
 for($i=0;$i -lt 5 -and $null -ne $cursor;$i++){
  if($cursor -is [System.Data.SqlClient.SqlException]){return [int]$cursor.Number}
  $cursor=$cursor.InnerException
 }
 return 0
}
function Remove-ITExamG1OwnedSql([bool]$iisGone){
 if(-not $script:createdSql){
  if($script:sqlInstallAttempted){Need (Test-ITExamG1OwnedSqlStopped) 'SQL setup left an unverified instance; no cleanup claim.'}
  return
 }
 $master=$null;$root=$null;$mode=$null;$authCleanup=$false
 try{
  $script:sqlCleanupStage='owned-instance'
  Need $iisGone 'Never remove a DB while owned IIS shutdown is unverified.'
  Need ($instance -ceq 'MSSQL16.SQLEXPRESS' -and $service -ceq 'MSSQL$SQLEXPRESS') 'Owned SQL identity mismatch.'
  [void](Confirm-ITExamG1OwnedSqlState)
  $root="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer"
  $mode=(Get-ItemProperty -LiteralPath $root).LoginMode
  Need ($mode -in @(1,2)) 'Unexpected disposable SQL auth mode.'
  if($mode -eq 2){
   # Never restart into Windows-only mode before the deletion proof. That was
   # the hosted NTLM failure. Use only the already verified isolated teardown
   # principal through the same exact loopback address while mixed mode is active.
   $script:sqlCleanupStage='cleanup-sql-auth-connect'
   Need ($script:cleanupCreated -and (Get-Service -Name $service).Status -eq 'Running') 'Teardown-only SQL auth unavailable; no fallback.'
   $master=ConnCleanup 'master';$master.Open()
   $script:sqlCleanupStage='cleanup-sql-auth-proof'
   VerifyCleanupPrincipal $master 'teardown';$authCleanup=$true
  }else{
   # Partial bootstrap only: Windows-only original verified local identity.
   # No mixed-mode reconnect, no alternate address or remote credentials.
   $script:sqlCleanupStage='partial-original-integrated-connect'
   $ownedService=Confirm-ITExamG1OwnedSqlState
   if($ownedService.state -ceq 'Stopped'){
    Start-Service -Name $service
    Save-ITExamG1OwnedSqlState
   }
   $master=Conn 'master';$master.Open();[void](Scope $master 'master')
   $admin=Query $master "SELECT IS_SRVROLEMEMBER('sysadmin') AS Admin"
   Need ([int]$admin.Rows[0].Admin -eq 1) 'Original partial-bootstrap principal not verified.'
  }
  $script:sqlCleanupStage='owned-marker-database'
  $catalog=Query $master "SELECT DB_ID(N'ITExam_LoadTest_CI') AS Fixture"
  if($script:createdDb){
   Need ($catalog.Rows[0].Fixture -ne [DBNull]::Value) 'Owned fixture unexpectedly missing.'
   $master.ChangeDatabase($db);[void](Scope $master $db)
   $marker=Query $master "SELECT CONVERT(nvarchar(128),value) AS Marker FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'"
   $source=Query $master "SELECT CONVERT(nvarchar(128),value) AS Source FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha'"
   Need ($marker.Rows.Count -eq 1 -and $marker.Rows[0].Marker -ceq 'isolated-staging' -and
    $source.Rows.Count -eq 1 -and $source.Rows[0].Source -ceq $lock.candidate.source_commit) 'Owned DB/source marker missing; refuse schema drop.'
   $master.ChangeDatabase('master')
   $script:sqlCleanupStage='drop-marked-db'
   Exec $master 'ALTER DATABASE [ITExam_LoadTest_CI] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [ITExam_LoadTest_CI]'
   $script:createdDb=$false
  }else{Need ($catalog.Rows[0].Fixture -eq [DBNull]::Value) 'Unexpected unowned DB exists.'}
  $check=Query $master "SELECT CASE WHEN DB_ID(N'ITExam_LoadTest_CI') IS NULL THEN 1 ELSE 0 END AS Gone"
  Need ([int]$check.Rows[0].Gone -eq 1) 'Owned marked database remains.'
  $script:ownedFixtureDbRemoved=$true
  $script:sqlCleanupStage='drop-two-scoped-msdb-users'
  $master.ChangeDatabase('msdb')
  foreach($login in @($script:clientLogin,$script:webLogin)){
   Exec $master "IF USER_ID(N'$login') IS NOT NULL DROP USER [$login];"
  }
  $check=Query $master "SELECT CASE WHEN USER_ID(N'ITExamLabClient') IS NULL AND USER_ID(N'ITExamLabWeb') IS NULL THEN 1 ELSE 0 END AS Gone"
  Need ([int]$check.Rows[0].Gone -eq 1) 'Owned scoped msdb users remain.'
  if($authCleanup){
   $check=Query $master "SELECT CASE WHEN USER_ID(N'ITExamLabCleanup') IS NOT NULL AND USER_NAME()=N'ITExamLabCleanup' THEN 1 ELSE 0 END AS Retained"
   Need ([int]$check.Rows[0].Retained -eq 1) 'Teardown-only msdb user retention unverified.'
   $script:cleanupMsdbUserRetained=$true
  }else{
   if($script:cleanupCreated){Exec $master "IF USER_ID(N'ITExamLabCleanup') IS NOT NULL DROP USER [ITExamLabCleanup];"}
   $check=Query $master "SELECT CASE WHEN USER_ID(N'ITExamLabCleanup') IS NULL THEN 1 ELSE 0 END AS Gone"
   Need ([int]$check.Rows[0].Gone -eq 1) 'Unexpected partial-bootstrap cleanup msdb user remains.'
  }
  $master.ChangeDatabase('master')
  $script:sqlCleanupStage='drop-two-scoped-logins'
  foreach($login in @($script:clientLogin,$script:webLogin)){
   Exec $master "IF SUSER_ID(N'$login') IS NOT NULL DROP LOGIN [$login];"
  }
  $check=Query $master "SELECT CASE WHEN DB_ID(N'ITExam_LoadTest_CI') IS NULL AND SUSER_ID(N'ITExamLabClient') IS NULL AND SUSER_ID(N'ITExamLabWeb') IS NULL THEN 1 ELSE 0 END AS Gone"
  Need ([int]$check.Rows[0].Gone -eq 1) 'Owned DB or two scoped SQL logins remain.'
  $script:ownedTwoScopedLoginsRemoved=$true
  if($authCleanup){
   # SQL Server cannot drop its currently active login. Disable it and verify
   # the disabled state while this exact connection is still alive. Never claim
   # that this third cleanup principal or its msdb user was dropped.
   $script:sqlCleanupStage='disable-cleanup-login'
   Exec $master 'ALTER LOGIN [ITExamLabCleanup] DISABLE;'
   $check=Query $master "SELECT CASE WHEN EXISTS(SELECT 1 FROM sys.sql_logins WHERE name=N'ITExamLabCleanup' AND is_disabled=1) AND EXISTS(SELECT 1 FROM sys.sql_logins WHERE sid=0x01 AND name=N'sa' AND is_disabled=1) THEN 1 ELSE 0 END AS Disabled"
   Need ([int]$check.Rows[0].Disabled -eq 1) 'Cleanup login disable/sa state unverified.'
   $script:cleanupPrincipalDisabled=$true
   Mark 'PASS exact marked database and two scoped users/logins absent; teardown-only SQL login disabled and verified, retained in owned disposable instance; exact service stop still required.'
  }elseif($script:cleanupCreated){
   $script:sqlCleanupStage='drop-partial-cleanup-login'
   Exec $master "IF SUSER_ID(N'ITExamLabCleanup') IS NOT NULL DROP LOGIN [ITExamLabCleanup];"
   $check=Query $master "SELECT CASE WHEN SUSER_ID(N'ITExamLabCleanup') IS NULL THEN 1 ELSE 0 END AS Gone"
   Need ([int]$check.Rows[0].Gone -eq 1) 'Partial-bootstrap cleanup login remains.'
   $script:cleanupPrincipalDropped=$true
  }else{
   $check=Query $master "SELECT CASE WHEN SUSER_ID(N'ITExamLabCleanup') IS NULL THEN 1 ELSE 0 END AS Gone"
   Need ([int]$check.Rows[0].Gone -eq 1) 'Unexpected partial-bootstrap cleanup login remains.'
  }
 }catch{
  Mark ('FAIL SQL teardown substage='+$script:sqlCleanupStage+' sqlNumber='+(Get-ITExamG1SafeSqlNumber $_))
  throw 'Owned SQL teardown failed; details suppressed.'
 }finally{
  if($master){$master.Dispose()}
  # Restore registry Windows-only without a mixed-mode service restart.
  # Stop the exact owned SQL service even if the deletion proof failed.
  try{
   if($root -and $mode -in @(1,2)){
    $script:sqlCleanupStage='restore-windows-only-ownership'
    [void](Confirm-ITExamG1OwnedSqlState)
    $root="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\MSSQL16.SQLEXPRESS\MSSQLServer"
    $script:sqlCleanupStage='restore-windows-only'
    Set-ItemProperty -LiteralPath $root -Name LoginMode -Value 1
    Need ((Get-ItemProperty -LiteralPath $root).LoginMode -eq 1) 'Owned SQL Windows-only mode not restored.'
    $script:sqlWindowsOnlyRestored=$true
   }
  }catch{
   Mark ('FAIL SQL teardown substage='+$script:sqlCleanupStage+' sqlNumber=0')
   throw 'Owned SQL Windows-only restoration failed closed.'
  }finally{
   try{
    # Re-read exact registry, service executable and recorded PID/start even
    # when the initial ownership check or registry restoration threw.
    $script:sqlCleanupStage='stop-owned-service-ownership'
    $ownedService=Confirm-ITExamG1OwnedSqlState
    $script:sqlCleanupStage='stop-owned-service'
    if($ownedService.state -ceq 'Running'){Stop-Service -Name $service -Force}
    Need (Test-ITExamG1OwnedSqlStopped) 'Owned SQL service failed to stop.'
    if($script:sqlWindowsOnlyRestored){Need ((Get-ItemProperty -LiteralPath $root).LoginMode -eq 1) 'Stopped SQL Windows-only registry verification failed.'}
   }catch{
    Mark ('FAIL SQL teardown substage='+$script:sqlCleanupStage+' sqlNumber=0')
    throw 'Owned SQL service stop failed closed.'
   }
  }
 }
}
function Remove-ITExamG1OwnedFirewall([bool]$iisGone,[bool]$sqlStopped){
 Assert-ITExamG1CleanupRelease $iisGone $sqlStopped
 foreach($name in @($script:guardedPrograms.Keys)){
  $found=Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
  if($found){
   $actual=[Environment]::ExpandEnvironmentVariables([string]($found|Get-NetFirewallApplicationFilter).Program)
   Need ($actual -ieq $script:guardedPrograms[$name]) 'Owned firewall identity changed.'
   Remove-NetFirewallRule -Name $name
  }
  Need (-not (Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue)) 'Owned firewall rule remains.'
 }
}
function Remove-ITExamG1OwnedHostCert([bool]$iisGone,[bool]$sqlStopped){
 Assert-ITExamG1CleanupRelease $iisGone $sqlStopped
 if($script:hostsTouched){
  Need ((Get-FileHash -LiteralPath $hosts -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $script:hostsAfterHash) 'Hosts changed outside owned edit; refuse overwrite.'
  [IO.File]::WriteAllBytes($hosts,$script:hostsBefore)
  Need ((Get-FileHash -LiteralPath $hosts -Algorithm SHA256).Hash.ToLowerInvariant() -ceq (Get-ITExamG1Sha256 $script:hostsBefore)) 'Hosts restoration not verified.'
 }
 if($cert){
  foreach($store in @('My','Root')){
   $path='Cert:\LocalMachine\'+$store+'\'+$cert.Thumbprint
   if(Test-Path $path){Remove-Item -LiteralPath $path -Force}
   Need (-not (Test-Path $path)) 'Owned temporary certificate remains.'
  }
 }
}
# Owned temporary file cleanup: fixed lab categories only, no ACL changes,
# no unowned process termination, and short retries solely for transient IO.
function Get-ITExamG1PrivateCategory([string]$name){
 if($name -ceq 'site'){return 'site'}
 if($name -ceq 'downloads'){return 'downloads'}
 if($name -ceq 'lab.cer'){return 'certificate-file'}
 if($name -cmatch '^route-probe-private-[0-9a-f]{32}$'){return 'probe-private'}
 return 'unexpected'
}
function Test-ITExamG1PrivateTransientCode([int]$code){return ($code -in @(32,33,145))}
function Get-ITExamG1PrivateIoCode($record){
 $cursor=$record.Exception
 for($i=0;$i -lt 5 -and $null -ne $cursor;$i++){
  if($cursor -is [IO.IOException] -or $cursor -is [UnauthorizedAccessException]){return [int]($cursor.HResult -band 65535)}
  $cursor=$cursor.InnerException
 }
 return 0
}
function Get-ITExamG1PrivateItemOrNull([string]$path){
 try{return Get-Item -LiteralPath $path -Force -ErrorAction Stop}
 catch [System.Management.Automation.ItemNotFoundException]{return $null}
}
function Confirm-ITExamG1PrivateRemovalShutdown([bool]$iisGone,[bool]$sqlStopped){
 Assert-ITExamG1CleanupRelease $iisGone $sqlStopped
 Need (-not $script:createdSite -and -not $script:createdPool -and (Test-ITExamG1OwnedSqlStopped)) 'Private removal requires current owned shutdown proof.'
 if(Get-Module WebAdministration){
  $manager=[Microsoft.Web.Administration.ServerManager]::new()
  try{
   Need ($null -eq $manager.Sites[$pool] -and $null -eq $manager.ApplicationPools[$pool] -and
         @($manager.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}).Count -eq 0) 'Owned IIS objects changed before private removal.'
  }finally{$manager.Dispose()}
 }else{Need ($null -eq $runtimeWorker) 'Owned IIS shutdown identity unavailable before private removal.'}
 if($runtimeWorker){
  $tracked=@{};$tracked[(Get-ITExamG1TrackedWorkerKey $runtimeWorker)]=$runtimeWorker
  Need (TrackedOwnedWorkersExited $tracked) 'Owned IIS worker reappeared before private removal.'
 }
}
function Assert-ITExamG1PrivateTree([string]$path,[string]$ownedParent){
 $script:privateTreeReason='outside-parent'
 $prefix=[IO.Path]::GetFullPath($ownedParent).TrimEnd('\')+'\'
 $full=[IO.Path]::GetFullPath($path)
 Need ($full.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) 'Private removal path outside owned parent.'
 $script:privateTreeReason='root-lookup'
 $item=Get-ITExamG1PrivateItemOrNull $full
 if($null -eq $item){$script:privateTreeReason='none';return}
 $script:privateTreeReason='root-link'
 Need (-not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Private removal root link refused.'
 if(-not $item.PSIsContainer){$script:privateTreeReason='none';return}
 $treePrefix=$full.TrimEnd('\')+'\'
 $pending=New-Object Collections.Generic.Stack[string]
 $pending.Push($full);$count=0
 while($pending.Count -gt 0){
  $dir=$pending.Pop()
  $script:privateTreeReason='tree-enumeration'
  foreach($child in @(Get-ChildItem -LiteralPath $dir -Force -ErrorAction Stop)){
   $count++
   $script:privateTreeReason='tree-count'
   Need ($count -le 20000) 'Private removal tree count refused.'
   $script:privateTreeReason='descendant-boundary'
   Need ([IO.Path]::GetFullPath($child.FullName).StartsWith($treePrefix,[StringComparison]::OrdinalIgnoreCase)) 'Private removal descendant boundary refused.'
   $script:privateTreeReason='descendant-link'
   Need (-not ($child.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Private removal descendant link refused.'
   if($child.PSIsContainer){$pending.Push($child.FullName)}
  }
 }
 $script:privateTreeReason='none'
}
function Remove-ITExamG1PrivateTarget([string]$path,[string]$ownedParent,[string]$category,[bool]$iisGone,[bool]$sqlStopped){
 Need ($category -cin @('site','downloads','certificate-file','probe-private','pinned-materialization')) 'Private removal path category refused.'
 $full=[IO.Path]::GetFullPath($path);$parent=[IO.Path]::GetFullPath($ownedParent).TrimEnd('\')
 Need ((Split-Path $full -Parent).TrimEnd('\') -ieq $parent) 'Private removal must be a direct owned child.'
 $name=[IO.Path]::GetFileName($full)
 Need (($category -ceq 'pinned-materialization' -and $name -ceq 'itexam-g1-route-pinned') -or
       ($category -cne 'pinned-materialization' -and (Get-ITExamG1PrivateCategory $name) -ceq $category)) 'Private removal path/category mismatch.'
 $script:privateTreeReason='none'
 for($attempt=1;$attempt -le 3;$attempt++){
  $phase='shutdown'
  try{
   Confirm-ITExamG1PrivateRemovalShutdown $iisGone $sqlStopped
   $phase='boundary-and-link'
   Assert-ITExamG1PrivateTree $path $ownedParent
   $item=Get-ITExamG1PrivateItemOrNull $path
   if($null -eq $item){return}
   $phase='delete'
   Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
   $phase='verify-absent'
   Need ($null -eq (Get-ITExamG1PrivateItemOrNull $path)) 'Owned private target remains.'
   return
  }catch{
   $code=Get-ITExamG1PrivateIoCode $_
   $reason=if($script:privateTreeReason -cin @('none','outside-parent','root-lookup','root-link','tree-enumeration','tree-count','descendant-boundary','descendant-link')){$script:privateTreeReason}else{'none'}
   Mark ('FAIL private removal category='+$category+' phase='+$phase+' reason='+$reason+' attempt='+$attempt+' ioCode='+$code)
   if($phase -cne 'delete' -or $attempt -ge 3 -or -not (Test-ITExamG1PrivateTransientCode $code)){throw 'Owned private removal failed closed.'}
   Start-Sleep -Seconds $attempt
  }
 }
}
# Remove only the previously generated synthetic connection-string leaf, with
# its existing protected ACL. No permission reset, ownership change or content read.
function Remove-ITExamG1PrivateSecretLeaf([bool]$iisGone,[bool]$sqlStopped){
 if(-not $script:privateSecretLeafExpected){
  Need ([string]::IsNullOrEmpty($script:privateConfig)) 'Unexpected private secret leaf identity.'
  return
 }
 $phase='shutdown'
 try{
  Confirm-ITExamG1PrivateRemovalShutdown $iisGone $sqlStopped
  Need ($script:ownedFixtureDbRemoved -and $script:ownedTwoScopedLoginsRemoved -and
    ($script:cleanupPrincipalDisabled -or $script:cleanupPrincipalDropped) -and $script:sqlWindowsOnlyRestored) 'Secret leaf deletion requires verified owned SQL teardown.'
  $phase='exact-path'
  $appData=Join-Path $site 'App_Data'
  $configDir=Join-Path $appData 'ITExamConfig'
  $leaf=Join-Path $configDir 'connectionStrings.config'
  Need ([IO.Path]::GetFullPath($script:privateConfig) -ieq [IO.Path]::GetFullPath($leaf)) 'Generated private secret leaf identity mismatch.'
  foreach($dir in @($site,$appData,$configDir)){
   $di=Get-ITExamG1PrivateItemOrNull $dir
   Need ($null -ne $di -and $di.PSIsContainer -and -not ($di.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
    $di.FullName -ieq [IO.Path]::GetFullPath($dir)) 'Private secret leaf ancestor boundary/link refused.'
  }
  $li=Get-ITExamG1PrivateItemOrNull $leaf
  if($null -ne $li){
   Need (-not $li.PSIsContainer -and -not ($li.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
         $li.FullName -ieq [IO.Path]::GetFullPath($leaf)) 'Private secret leaf is not the exact regular file.'
   $phase='delete-existing-acl'
   Remove-Item -LiteralPath $leaf -Force -ErrorAction Stop
  }
  $phase='verify-absent'
  Need ($null -eq (Get-ITExamG1PrivateItemOrNull $leaf)) 'Exact private synthetic secret leaf remains.'
  $script:privateSecretLeafRemoved=$true
  Mark 'PASS exact owned synthetic secret config leaf absent, existing ACL unchanged.'
 }catch{
  Mark ('FAIL private removal category=secret-config-leaf phase='+$phase+' ioCode='+(Get-ITExamG1PrivateIoCode $_))
  throw 'Exact private synthetic secret leaf cleanup failed closed.'
 }
}
function Remove-ITExamG1PrivateFiles([bool]$iisGone,[bool]$sqlStopped){
 Assert-ITExamG1CleanupRelease $iisGone $sqlStopped
 Confirm-ITExamG1PrivateRemovalShutdown $iisGone $sqlStopped
 # The two private roots must be direct children of the exact runner-owned
 # temp directory. Refuse a relative/redirected/reparse ancestor before any deletion.
 $rawTemp=[string]$env:RUNNER_TEMP
 Need ($rawTemp -cmatch '^[A-Za-z]:\\' -and $rawTemp -notmatch '(^|[\\/])\.\.?([\\/]|$)') 'Runner temp lexical path refused.'
 $lexical=[IO.Path]::GetFullPath($rawTemp).TrimEnd('\')
 $resolved=Resolve-Path -LiteralPath $rawTemp -ErrorAction Stop
 Need ($resolved.Provider.Name -ceq 'FileSystem') 'Runner temp filesystem provider refused.'
 $temp=[IO.Path]::GetFullPath($resolved.ProviderPath).TrimEnd('\')
 Need ($temp -ieq $lexical -and $rawTemp.TrimEnd('\') -ieq $lexical -and $temp -ine [IO.Path]::GetPathRoot($temp).TrimEnd('\')) 'Runner temp lexical/resolved path mismatch.'
 $ancestor=Get-Item -LiteralPath $temp -Force -ErrorAction Stop
 Need ($ancestor.FullName -ieq $temp) 'Runner temp directory identity mismatch.'
 $depth=0
 while($null -ne $ancestor){
  $depth++
  Need ($depth -le 32 -and $ancestor.PSIsContainer -and -not ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Runner temp ancestor directory/reparse guard refused.'
  if($null -eq $ancestor.Parent){break}
  $ancestor=Get-Item -LiteralPath $ancestor.Parent.FullName -Force -ErrorAction Stop
 }
 Need ([IO.Path]::GetFullPath($lab) -ieq (Join-Path $temp 'itexam-iis-load-lab')) 'Owned lab root mismatch.'
 $rootItem=Get-ITExamG1PrivateItemOrNull $lab
 Need ($null -ne $rootItem -and $rootItem.PSIsContainer -and -not ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Owned lab root missing or linked.'
 $reportItem=Get-ITExamG1PrivateItemOrNull $report
 Need ($null -ne $reportItem -and $reportItem.PSIsContainer -and -not ($reportItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Owned report root missing or linked.'
 # Classify every direct child before deleting any; report is always preserved.
 $children=@(Get-ChildItem -LiteralPath $lab -Force -ErrorAction Stop|Where-Object{$_.FullName -ine $report})
 foreach($item in $children){
  $category=Get-ITExamG1PrivateCategory $item.Name
  if($category -ceq 'unexpected'){Mark 'FAIL private removal category=unexpected phase=whitelist ioCode=0';throw 'Unrecognized root child; private removal refused.'}
 }
 # The synthetic secret leaf must be absent before removing the site tree.
 Remove-ITExamG1PrivateSecretLeaf $iisGone $sqlStopped
 foreach($item in $children){
  Remove-ITExamG1PrivateTarget $item.FullName $lab (Get-ITExamG1PrivateCategory $item.Name) $iisGone $sqlStopped
 }
 if($null -ne (Get-ITExamG1PrivateItemOrNull $pinnedRoot)){
  Need $script:pinnedOwned 'Pinned materialization ownership unverified; refuse removal.'
  Need ([IO.Path]::GetFullPath($pinnedRoot) -ieq (Join-Path $temp 'itexam-g1-route-pinned')) 'Pinned directory mismatch.'
  Remove-ITExamG1PrivateTarget $pinnedRoot $temp 'pinned-materialization' $iisGone $sqlStopped
 }
 Need ($null -eq (Get-ITExamG1PrivateItemOrNull $pinnedRoot)) 'Pinned temporary files remain.'
 Need (@(Get-ChildItem -LiteralPath $lab -Force -ErrorAction Stop|Where-Object{$_.FullName -ine $report}).Count -eq 0) 'Owned private lab files remain.'
}
function Protect-ITExamG1Report{
 $secrets=@($script:clientPassword,$script:webPassword,$script:fixturePassword,$script:cleanupPassword)|Where-Object{$_}
 $leaked=$false
 foreach($file in @(Get-ChildItem -LiteralPath $report -File -Recurse)){
  try{
   $value=[IO.File]::ReadAllText($file.FullName)
   foreach($secret in $secrets){
    if($value.Contains($secret) -or ($secret.StartsWith('Qa!9') -and $value.Contains($secret.Substring(4))) -or $value.Contains([Uri]::EscapeDataString($secret))){
     Remove-Item -LiteralPath $file.FullName -Force;$leaked=$true;break
    }
   }
  }catch{if(Test-Path -LiteralPath $file.FullName){Remove-Item -LiteralPath $file.FullName -Force};$leaked=$true}
 }
 Need (-not $leaked) 'Private credential evidence withheld.'
}
try{
 Set-Location $repo;Add-Type -AssemblyName System.Data
 $stage='upfront custom function dispatch guard';Assert-ITExamLabFunctionResolution 'upfront'
 $stage='upfront credential-free canonical builder guard';VerifyDummyBuilder
 Need ((Get-PSDrive -Name C).Free -ge 8GB) 'Insufficient system drive space (8 GiB minimum).'
 foreach($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH','GOOGLE_APPLICATION_CREDENTIALS','K6_CLOUD_TOKEN','K6_CLOUD_STACK_ID','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){[Environment]::SetEnvironmentVariable($key,$null,'Process')}
 $stage='offline scope/fixture guard tests'
 Native 'node.exe' @('loadtest/test_route_security_scope.mjs')
 Native 'python.exe' @('-B','loadtest/test_g1_route_ci_sql.py')
 Native 'python.exe' @('-B','loadtest/test_g1_route_reconcile.py')
 $stage='consume exact pinned G1+ static SQL (no generator/runtime execution)'
 $verified=Get-Content -LiteralPath (Join-Path $pinnedRoot 'verified.json') -Raw|ConvertFrom-Json
 Need ($verified.verified -eq $true -and $verified.executed_runtime -eq $false -and $verified.executed_sql -eq $false -and
  $verified.approved_lock_sha256 -ceq $ApprovedLockSha256 -and $verified.source_commit -ceq $lock.candidate.source_commit -and
  $verified.source_tree -ceq $lock.candidate.source_tree -and $verified.dll_sha256 -ceq $lock.runtime.dll_sha256 -and
  $verified.sql_sha256 -ceq $lock.schema.sql_sha256 -and $verified.migration_count -eq @($lock.schema.migration_ids).Count) 'No exact verified pinned materialization.'
 $schemaRoot=Join-Path $pinnedRoot 'schema'
 $schema=Join-Path $schemaRoot 'full-schema-REVIEW-ONLY.sql';$ids=Join-Path $schemaRoot 'migration-ids.txt';$manifest=Join-Path $schemaRoot 'manifest.json'
 Need (@(Get-ChildItem -LiteralPath $schemaRoot -Force).Count -eq 3 -and
  (Get-Item -LiteralPath $schema).Length -eq [long]$lock.schema.sql_bytes -and
  (Get-FileHash -LiteralPath $schema -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.schema.sql_sha256 -and
  (Get-FileHash -LiteralPath $ids -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.schema.ids_sha256 -and
  (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.schema.manifest_sha256) 'Exact pinned SQL or manifest changed.'
 $raw=Get-Content -LiteralPath $schema -Raw -Encoding UTF8
 $idList=@(Get-Content -LiteralPath $ids -Encoding UTF8)
 Assert-ITExamG1SameIds $idList $lock.schema.migration_ids
 Assert-ITExamG1SqlSafety $raw $idList
 $script:pinnedOwned=$true
 Mark ('PASS exact static reviewed schema and ordered IDs count='+$idList.Count+'; no artifact executable.')
 $stage='install SQL Express'
 Need ((Get-PSDrive -Name C).Free -ge 7GB) 'Insufficient remaining disk for full SQL Express.'
 Need (-not (Get-Service -Name 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue)) 'Unexpected preexisting SQL instance.'
 $priorSql=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL' -ErrorAction SilentlyContinue).SQLEXPRESS
 Need ([string]::IsNullOrEmpty([string]$priorSql)) 'Unexpected preexisting SQL registry instance.'
 Need (-not (Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'Microsoft SQL Server\MSSQL16.SQLEXPRESS\MSSQL\Binn\sqlservr.exe'))) 'Unexpected preexisting SQL Express executable.'
 $installer=Join-Path $downloads 'SQL2022-SSEI-Expr.exe'
 # Microsoft official download ID 108838 + pinned sha from official Microsoft WinGet package manifest.
 Invoke-WebRequest -UseBasicParsing -Uri 'https://download.microsoft.com/download/29654887-7cde-4397-bba3-d7f087970845/SQL2022-SSEI-Expr.exe' -OutFile $installer -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ceq 'E2B8E8AAD30D8B1A1922C6C0976C806F0A2E08D04B2DE100A9D70B9F94750BB1') 'SQL installer checksum mismatch.'
 Need ((Get-AuthenticodeSignature -LiteralPath $installer).Status -eq 'Valid') 'SQL installer signature unverified.'
 $script:sqlInstallAttempted=$true
 $p=Start-Process -FilePath $installer -ArgumentList @('/IACCEPTSQLSERVERLICENSETERMS','/ENU','/ACTION=Install','/quiet') -PassThru
 if(-not $p.WaitForExit(900000)){try{$p.Kill();[void]$p.WaitForExit(30000)}catch{};throw 'Owned SQL installer exceeded 15 minutes.'}
 Need ($p.ExitCode -eq 0) "SQL install failed or requires reboot, exit=$($p.ExitCode)."
 $service='MSSQL$SQLEXPRESS'
 Need (Get-Service -Name $service -ErrorAction SilentlyContinue) 'Full SQL Express service not available.'
 $instance=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL').SQLEXPRESS
 Need ($instance -ceq 'MSSQL16.SQLEXPRESS') 'Unexpected SQL Express registry instance.'
 $script:createdSql=$true
 Save-ITExamG1OwnedSqlState
 $tcp="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer\SuperSocketNetLib\Tcp"
 Set-ItemProperty -LiteralPath $tcp -Name Enabled -Value 1;Set-ItemProperty -LiteralPath $tcp -Name ListenOnAllIps -Value 0
 $loop=@()
 foreach($ip in (Get-ChildItem -LiteralPath $tcp|Where-Object{$_.PSChildName -match '^IP[0-9]+$'})){
  $value=Get-ItemProperty -LiteralPath $ip.PSPath
  if($value.IpAddress -eq '127.0.0.1'){$loop+=@($ip);Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value 1;Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpDynamicPorts -Value '';Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpPort -Value ([string]$sqlPort)}else{Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value 0}
 }
 Need ($loop.Count -eq 1) 'SQL loopback IP not uniquely present.'
 [void](Confirm-ITExamG1OwnedSqlState)
 Restart-Service -Name $service -Force
 Save-ITExamG1OwnedSqlState
 $ready=$false;$master=$null
 # Early integrated bootstrap has succeeded in prior attempts. Retain one actual verified connection until all provisioning is finished.
 for($i=0;$i -lt 10 -and -not $ready;$i++){
  $master=Conn 'master'
  try{$master.Open();$version=Scope $master 'master';$ready=$true}catch{$master.Dispose();$master=$null;if($i -eq 9){throw};Start-Sleep -Seconds 3}
 }
 Need $ready 'Full SQL TCP health failed.'
 try{
  $listeners=@(Get-NetTCPConnection -LocalPort $sqlPort -State Listen -ErrorAction SilentlyContinue)
  Need ($listeners.Count -ge 1 -and @($listeners|Where-Object{$_.LocalAddress -ne '127.0.0.1'}).Count -eq 0) 'SQL not bound exclusively to IPv4 loopback.'
  Mark "PASS full SQL Express $version TCP loopback."
  $stage='single early integrated bootstrap: schema and scoped SQL identities'
  $t=Query $master "SELECT CASE WHEN DB_ID(N'ITExam_LoadTest_CI') IS NULL THEN 1 ELSE 0 END AS Fresh"
  Need ([int]$t.Rows[0].Fresh -eq 1) 'Existing fixture DB.'
  Exec $master 'CREATE DATABASE [ITExam_LoadTest_CI]';$script:createdDb=$true
  Exec $master 'ALTER DATABASE [ITExam_LoadTest_CI] SET COMPATIBILITY_LEVEL=130'
  $master.ChangeDatabase($db);[void](Scope $master $db)
  $t=Query $master "SELECT COUNT(*) AS UserTables FROM sys.tables WHERE is_ms_shipped=0"
  Need ([int]$t.Rows[0].UserTables -eq 0) 'Fixture catalog must be empty before static SQL.'
  Exec $master "EXEC sys.sp_addextendedproperty @name=N'ITExam.LoadTest',@value=N'isolated-staging'"
  Exec $master ("EXEC sys.sp_addextendedproperty @name=N'ITExam.RuntimeSourceSha',@value=N'"+$lock.candidate.source_commit+"'")
  $t=Query $master "SELECT CONVERT(varchar(32),value) AS Marker FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'"
  Need ($t.Rows.Count -eq 1 -and $t.Rows[0].Marker -ceq 'isolated-staging') 'Fresh catalog marker verification failed.'
  Mark 'PASS fresh empty loopback marker catalog before static schema execution.'
  # EF generator outputs ordinary GO-separated batches; no sqlcmd commands, includes or remote execution.
  Need ($raw -notmatch '(?im)^\s*[:!]|^\s*GO\s+[0-9]+') 'Unexpected SQL batch directive.'
  foreach($batch in [regex]::Split($raw,'(?im)^[ \t]*GO[ \t]*(?:--[^\r\n]*)?\r?$')){if(-not [string]::IsNullOrWhiteSpace($batch)){Exec $master $batch}}
  $t=Query $master "SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration' ORDER BY MigrationId"
  Assert-ITExamG1SameIds @($t.Rows|ForEach-Object{[string]$_.MigrationId}) $lock.schema.migration_ids
  $all=Query $master "SELECT COUNT_BIG(*) AS Total FROM dbo.__MigrationHistory"
  Need ([long]$all.Rows[0].Total -eq @($idList).Count) 'Unexpected EF migration context or ID.'
  [void](Scope $master $db)
  $t=Query $master "SELECT CONVERT(varchar(32),value) AS Marker FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'"
  Need ($t.Rows.Count -eq 1 -and $t.Rows[0].Marker -ceq 'isolated-staging') 'Catalog marker mismatch after static schema.'
  $stage='bootstrap exact session schema';Exec $master 'CREATE TABLE dbo.ASPStateTempSessions (SessionId nvarchar(88) NOT NULL PRIMARY KEY CLUSTERED, Created datetime NOT NULL DEFAULT GETUTCDATE(), Expires datetime NOT NULL, LockDate datetime NOT NULL, LockDateLocal datetime NOT NULL, LockCookie int NOT NULL, Timeout int NOT NULL, Locked bit NOT NULL, SessionItemLong image NULL, Flags int NOT NULL DEFAULT 0); CREATE NONCLUSTERED INDEX Index_Expires ON dbo.ASPStateTempSessions(Expires);'
  $master.ChangeDatabase('master');[void](Scope $master 'master')
  $stage='bootstrap random scoped SQL logins';$script:clientPassword=RandomLabPassword;$script:webPassword=RandomLabPassword
  Need ($script:clientPassword -cne $script:webPassword) 'Credentials must be independent.'
  CreateSqlLogin $master $script:clientLogin $script:clientPassword
  CreateSqlLogin $master $script:webLogin $script:webPassword
  # Explicitly keep default sa disabled. Never enable or use it.
  $sa=Query $master "SELECT name,is_disabled FROM sys.sql_logins WHERE sid=0x01"
  Need ($sa.Rows.Count -eq 1 -and $sa.Rows[0].name -ceq 'sa' -and $sa.Rows[0].is_disabled) 'sa must already be disabled.'
  $stage='bootstrap limited catalog permissions';$master.ChangeDatabase($db)
  foreach($login in @($script:clientLogin,$script:webLogin)){Exec $master "CREATE USER [$login] FOR LOGIN [$login] WITH DEFAULT_SCHEMA=dbo; ALTER ROLE db_datareader ADD MEMBER [$login]; ALTER ROLE db_datawriter ADD MEMBER [$login];"}
  # msdb permits guest connectivity by default; explicitly deny these synthetic principals access.
  $master.ChangeDatabase('msdb')
  foreach($login in @($script:clientLogin,$script:webLogin)){Exec $master "CREATE USER [$login] FOR LOGIN [$login]; DENY CONNECT TO [$login];"}
  $master.ChangeDatabase('master')
  # No other user databases; the two new SQL logins have only catalog CRUD plus normal public master/tempdb behavior.
  $t=Query $master "SELECT COUNT(*) AS OtherUserDBs FROM sys.databases WHERE database_id > 4 AND name<>N'ITExam_LoadTest_CI'"
  Need ([int]$t.Rows[0].OtherUserDBs -eq 0) 'Unexpected other SQL catalog.'
  $stage='bootstrap isolated teardown-only principal'
  $admin=Query $master "SELECT IS_SRVROLEMEMBER('sysadmin') AS Admin,CASE WHEN SUSER_ID(N'ITExamLabCleanup') IS NULL THEN 1 ELSE 0 END AS Fresh"
  Need ([int]$admin.Rows[0].Admin -eq 1 -and [int]$admin.Rows[0].Fresh -eq 1) 'Fresh teardown bootstrap identity refused.'
  $script:cleanupPassword=RandomLabPassword
  Need ($script:cleanupPassword -cne $script:clientPassword -and $script:cleanupPassword -cne $script:webPassword) 'Independent teardown credential required.'
  try{Exec $master "CREATE LOGIN [ITExamLabCleanup] WITH PASSWORD=N'$script:cleanupPassword', DEFAULT_DATABASE=master, CHECK_POLICY=ON, CHECK_EXPIRATION=OFF;"}catch{throw 'Teardown login creation failed; details suppressed.'}
  $script:cleanupCreated=$true
  # Required server permission applies only to this fresh loopback instance.
  # Do not grant sysadmin, CONTROL SERVER, ALTER ANY DATABASE or other role.
  Exec $master 'GRANT ALTER ANY LOGIN TO [ITExamLabCleanup];'
  $master.ChangeDatabase($db)
  Exec $master 'CREATE USER [ITExamLabCleanup] FOR LOGIN [ITExamLabCleanup]; GRANT CONTROL ON DATABASE::[ITExam_LoadTest_CI] TO [ITExamLabCleanup];'
  $master.ChangeDatabase('msdb')
  Exec $master 'CREATE USER [ITExamLabCleanup] FOR LOGIN [ITExamLabCleanup]; GRANT ALTER ANY USER TO [ITExamLabCleanup];'
  $master.ChangeDatabase('master')
  Mark ('PASS fresh marker DB, exact '+$idList.Count+' migrations, session schema and two non-admin scoped SQL logins; sa disabled; teardown-only credential prepared privately.')
 }finally{$master.Dispose()}
 $stage='enable mixed mode in exact disposable SQL Express instance'
 $sqlRoot="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer"
 [void](Confirm-ITExamG1OwnedSqlState)
 Need ((Get-ItemProperty -LiteralPath $sqlRoot).LoginMode -eq 1) 'Expected Windows-only initial mode.'
 Set-ItemProperty -LiteralPath $sqlRoot -Name LoginMode -Value 2
 [void](Confirm-ITExamG1OwnedSqlState)
 Restart-Service -Name $service -Force
 Save-ITExamG1OwnedSqlState
 $listeners=@();for($i=0;$i -lt 10 -and $listeners.Count -eq 0;$i++){$listeners=@(Get-NetTCPConnection -LocalPort $sqlPort -State Listen -ErrorAction SilentlyContinue);if($listeners.Count -eq 0){Start-Sleep -Seconds 2}}
 Need ($listeners.Count -ge 1 -and @($listeners|Where-Object{$_.LocalAddress -ne '127.0.0.1'}).Count -eq 0) 'SQL TCP loopback failed after mixed-mode restart.'
 Mark 'PASS exact SQL Express mixed mode configured, no additional integrated reconnect attempted.'
 $stage='install k6 and full IIS'
 $odbc=Join-Path $downloads 'msodbcsql18.msi'
 # Microsoft WinGet manifest Microsoft.msodbcsql.18 v18.7.1.1, US x64; explicit official download and SHA.
 Invoke-WebRequest -UseBasicParsing -Uri 'https://download.microsoft.com/download/d624e1c6-293b-4d6f-91b8-6e515a5d6a77/amd64/1033/msodbcsql.msi' -OutFile $odbc -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $odbc -Algorithm SHA256).Hash -ceq '21EF69E4B942F18ACED55FA7C3A8D7263004E113A96690BAC7509645E1B1A310') 'ODBC driver installer checksum mismatch.'
 Need ((Get-AuthenticodeSignature -LiteralPath $odbc).Status -eq 'Valid') 'ODBC driver signature unverified.'
 $odbcInstall=Start-Process -FilePath msiexec.exe -ArgumentList @('/i',('"'+$odbc+'"'),'/quiet','/norestart','IACCEPTMSODBCSQLLICENSETERMS=YES') -PassThru
 if(-not $odbcInstall.WaitForExit(180000)){try{$odbcInstall.Kill();[void]$odbcInstall.WaitForExit(30000)}catch{};throw 'Owned ODBC installer timed out.'}
 Need ($odbcInstall.ExitCode -eq 0) 'ODBC driver setup failed or needs restart.'
 Native 'python.exe' @('-m','pip','install','--disable-pip-version-check','--only-binary=:all:','pyodbc==5.2.0')
 Native 'python.exe' @('-c',"import pyodbc; assert 'ODBC Driver 18 for SQL Server' in pyodbc.drivers()")
 $kzip=Join-Path $downloads 'k6.zip'
 Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/grafana/k6/releases/download/v1.3.0/k6-v1.3.0-windows-amd64.zip' -OutFile $kzip -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $kzip -Algorithm SHA256).Hash.ToLowerInvariant() -ceq '06a15d69869efb9261e6c132af64078731ad7d048095eaca05198daacb17686d') 'k6 official release checksum mismatch.'
 Expand-Archive -LiteralPath $kzip -DestinationPath (Join-Path $downloads 'k6')
 $script:k6=(Get-ChildItem -LiteralPath (Join-Path $downloads 'k6') -Filter k6.exe -Recurse -File|Select-Object -First 1).FullName
 Need ((Get-FileHash -LiteralPath $script:k6 -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.k6_exe_sha256) 'Exact k6 executable SHA mismatch.'
 Native $script:k6 @('version')
 Import-Module ServerManager
 $f=Install-WindowsFeature -Name Web-Server,Web-Asp-Net45,Web-Scripting-Tools,Web-AppInit -IncludeManagementTools
 Need ($f.Success -and $f.RestartNeeded.ToString() -eq 'No') 'IIS features unavailable or reboot needed.'
 Import-Module WebAdministration
 if(-not ('Microsoft.Web.Administration.ServerManager' -as [type])){Add-Type -Path (Join-Path $env:WINDIR 'System32\inetsrv\Microsoft.Web.Administration.dll')}
 Need (-not (Test-Path "IIS:\AppPools\$pool") -and -not (Test-Path "IIS:\Sites\$pool")) 'Existing lab pool/site.'
 Copy-ITExamVerifiedCandidateOverlay
 Config $site
 [xml]$web=Get-Content -LiteralPath (Join-Path $site 'Web.config') -Raw
 Need ($web.configuration.'system.web'.compilation.debug -ceq 'false' -and $web.configuration.'system.web'.customErrors.mode -ceq 'On') 'Candidate release error/debug mode differs.'
 $web.configuration.'system.webServer'.modules.SetAttribute('runAllManagedModulesForAllRequests','true')
 $web.Save((Join-Path $site 'Web.config'))
 Need (@(Get-ChildItem -LiteralPath $site -Recurse -File|Where-Object{$_.Name -match '^(keys_sa|SA)\.json$'}).Count -eq 0) 'External key files forbidden.'
 $hosts=Join-Path $env:WINDIR 'System32\drivers\etc\hosts'
 Need ((Get-Content -LiteralPath $hosts -Raw) -notmatch [regex]::Escape($hostName)) 'Existing lab hosts entry.'
 $script:hostsBefore=[IO.File]::ReadAllBytes($hosts)
 $script:hostsTouched=$true
 Add-Content -LiteralPath $hosts -Value @('',('127.0.0.1 '+$hostName)) -Encoding ASCII
 $script:hostsAfterHash=(Get-FileHash -LiteralPath $hosts -Algorithm SHA256).Hash.ToLowerInvariant()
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
 $stage='configure private web SQL auth and pre-isolation proof'
 $script:python=(Get-Command python.exe -ErrorAction Stop).Source
 $webSid=PrivateWebConfig
 Need ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped' -and -not (Test-Path "IIS:\Sites\$pool")) 'Site/pool must remain stopped or absent before firewall.'
 SqlProof 'pre-block'
 $stage='pre-block teardown-only SQL permission proof'
 SqlCleanupProof 'pre-block'
 $stage='enforce and verify non-loopback outbound firewall'
 Need (@(Get-NetFirewallProfile|Where-Object{-not $_.Enabled}).Count -eq 0) 'Firewall inactive.'
 BlockExternal 'ITExamLoadLab-IIS' (Join-Path $env:WINDIR 'System32\inetsrv\w3wp.exe')
 BlockExternal 'ITExamLoadLab-k6' $script:k6
 $sqlpid=(Get-CimInstance Win32_Service|Where-Object{$_.Name -ceq $service}).ProcessId
 BlockExternal 'ITExamLoadLab-SQL' (Get-Process -Id $sqlpid).Path
 BlockExternal 'ITExamLoadLab-ClientPython' $script:python
 VerifyNetworkIsolation
 Mark 'PASS non-loopback outbound firewall filters active for IIS, SQL, k6 and local Python.'
 $stage='post-isolation scoped SQL authentication'
 SqlProof 'post-block'
 $stage='post-block teardown-only SQL permission proof'
 SqlCleanupProof 'post-block'
 VerifyNetworkIsolation
 $stage='verified existing schema generated site config before first start'
 $generatedWebHash=SetVerifiedExistingSchemaConfig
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
 Need ((Get-FileHash -LiteralPath (Join-Path $site 'Web.config') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $generatedWebHash) 'Generated Web.config changed before boot.'
 Assert-ITExamCandidateDll
 $r=Invoke-WebRequest -UseBasicParsing -Uri "$base/Account/Login" -MaximumRedirection 0 -TimeoutSec 90
 Need ($r.StatusCode -eq 200 -and $r.Content.Contains('__RequestVerificationToken')) 'Expected real login form unavailable.'
 Assert-ITExamCandidateDll
 $runtimeWorker=OneOwnedWorker
 Mark 'PASS IIS worker exact MWA pool, PID/start identity and verified local web SID.'
 SqlProof 'post-boot'
 $stage='post-boot teardown-only SQL permission proof'
 SqlCleanupProof 'post-boot'
 Mark 'PASS full IIS HTTPS login and isolated zero-Drive fixture.'
 Need ((Get-FileHash -LiteralPath (Join-Path $site 'Web.config') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $generatedWebHash) 'Generated Web.config changed after boot.'
 $b=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();try{$rng.GetBytes($b)}finally{$rng.Dispose()}
 $script:fixturePassword='QA!' + [Convert]::ToBase64String($b);[Array]::Clear($b,0,$b.Length)
 $env:LOADTEST_PASSWORD=$script:fixturePassword;Write-Output "::add-mask::$env:LOADTEST_PASSWORD"
 $stage='one fresh synthetic route fixture'
 $fixtureText=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\g1_route_seed.py'),'--run','routeg1') $true
 $fixture=$fixtureText|ConvertFrom-Json
 Need ($fixture.QA_PREFIX -ceq 'lt_routeg1' -and $fixture.STUDENTS -eq 1 -and [int]$fixture.examId -gt 0 -and
        [int]$fixture.topicId -gt 0 -and [int]$fixture.lessonId -gt 0) 'Wrong synthetic route fixture.'
 $stage='guarded real HTTP route probe'
 $probeManifest=Join-Path $downloads 'runtime-manifest.json'
 Copy-Item -LiteralPath (Join-Path $pinnedRoot 'runtime\manifest.json') -Destination $probeManifest
 Need ((Get-FileHash -LiteralPath $probeManifest -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $lock.runtime.manifest_sha256) 'Probe manifest copy mismatch.'
 $env:ITEXAM_ROUTE_CLIENT_SQL_PASSWORD=$script:clientPassword
 try{
  & (Join-Path $repo 'tools\Invoke-CiRouteSecurityProbe.ps1') -ApprovedRef $env:GITHUB_REF -ApprovedHarnessSha $env:GITHUB_SHA `
    -ApprovedRuntimeSha $lock.candidate.source_commit -ApprovedManifestSha256 $lock.runtime.manifest_sha256 `
    -ApprovedDllSha256 $lock.runtime.dll_sha256 -ApprovedK6Sha256 $lock.k6_exe_sha256 -ManifestPath $probeManifest -K6Path $script:k6 `
    -MigrationCount (@($lock.schema.migration_ids).Count) -Prefix $fixture.QA_PREFIX -ExamId $fixture.examId -TopicId $fixture.topicId -LessonId $fixture.lessonId
 }finally{[Environment]::SetEnvironmentVariable('ITEXAM_ROUTE_CLIENT_SQL_PASSWORD',$null,'Process')}
 $stage='positive answer ACK and receipt SQL reconciliation'
 $evidence=Join-Path $report 'route-security\positive-console.log'
 $reconcileText=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\g1_route_reconcile.py'),'--database',$db,'--port',[string]$sqlPort,'--prefix',$fixture.QA_PREFIX,'--exam-id',[string]$fixture.examId,'--students','1','--mode','exam','--evidence',$evidence)
 $reconcile=$reconcileText|ConvertFrom-Json
 Need ($reconcile.result -ceq 'PASS' -and $reconcile.fixture -ceq $fixture.QA_PREFIX -and $reconcile.students -eq 1 -and
       [int]$reconcile.acknowledgements -eq 4 -and [int]$reconcile.latest_answers_verified -eq 3 -and
       $reconcile.duplicate_attempts -eq 0 -and $reconcile.mismatched_acknowledged_answers -eq 0) 'Positive protected exam ACK/receipt SQL reconciliation failed.'
 $reconcileText|Set-Content -LiteralPath (Join-Path $report 'route-security\sql-reconcile.json') -Encoding UTF8
 Assert-ITExamCandidateDll;VerifyNetworkIsolation
 Need ((Get-FileHash -LiteralPath (Join-Path $site 'Web.config') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $generatedWebHash) 'Generated Web.config changed.'
 Mark 'PASS route HTTP, scoped SQL digest, protected exam ACK/receipt, draw.io and lesson POST/GET; teardown still required.'
}catch{
 Mark ('STOP stage='+$stage+' sqlNumber='+(Get-ITExamG1SafeSqlNumber $_)+'; no successful release or hosting inference. Sensitive error details suppressed.')
 throw 'Disposable G1 route lab stopped.'
}finally{
 [Environment]::SetEnvironmentVariable('LOADTEST_PASSWORD',$null,'Process')
 [Environment]::SetEnvironmentVariable('ITEXAM_ROUTE_CLIENT_SQL_PASSWORD',$null,'Process')
 $iisGone=Cleanup-ITExamG1Step 'site/pool/owned worker' {Remove-ITExamG1OwnedIis}
 $sqlGone=Cleanup-ITExamG1Step 'marked DB/two scoped logins/SQL service' {Remove-ITExamG1OwnedSql $iisGone}
 $sqlStopped=Cleanup-ITExamG1Step 'exact owned SQL service stopped' {Need (Test-ITExamG1OwnedSqlStopped) 'Owned SQL service stop identity unverified.'}
 # Preserve egress deny and supporting files until both independent shutdown proofs pass.
 $firewallGone=Cleanup-ITExamG1Step 'owned firewall rules' {Remove-ITExamG1OwnedFirewall $iisGone $sqlStopped}
 $hostGone=Cleanup-ITExamG1Step 'owned hosts edit/certificate' {Remove-ITExamG1OwnedHostCert $iisGone $sqlStopped}
 $privateGone=Cleanup-ITExamG1Step 'owned private site/downloads/materialized files' {Remove-ITExamG1PrivateFiles $iisGone $sqlStopped}
 $reportSafe=Cleanup-ITExamG1Step 'report secret scan' {Protect-ITExamG1Report}
 $script:clientPassword=$null;$script:webPassword=$null;$script:fixturePassword=$null;$script:cleanupPassword=$null
 [ordered]@{sitePoolWorkerRemoved=$iisGone;databaseLoginsServiceRemoved=$sqlGone;exactSqlServiceStopped=$sqlStopped;firewallRestored=$firewallGone;
  ownedFixtureDbRemoved=$script:ownedFixtureDbRemoved;ownedTwoScopedLoginsRemoved=$script:ownedTwoScopedLoginsRemoved;
  cleanupPrincipalDisabled=$script:cleanupPrincipalDisabled;cleanupPrincipalDropped=$script:cleanupPrincipalDropped;cleanupMsdbUserRetained=$script:cleanupMsdbUserRetained;
  sqlWindowsOnlyRestored=$script:sqlWindowsOnlyRestored;
  hostsCertificateRestored=$hostGone;privateFilesRemoved=$privateGone;privateSecretLeafExpected=$script:privateSecretLeafExpected;privateSecretLeafRemoved=$script:privateSecretLeafRemoved;reportSafe=$reportSafe;
  allPassed=($script:cleanupFailures.Count -eq 0);failureLabels=@($script:cleanupFailures)
 }|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $report 'cleanup.json') -Encoding UTF8
 if($script:cleanupFailures.Count -ne 0){throw 'G1 route lab cleanup gate failed; hosted VM disposal is not a verified teardown substitute.'}
 Mark 'PASS verified complete owned teardown; this is synthetic isolated HTTP/SQL evidence only.'
}
