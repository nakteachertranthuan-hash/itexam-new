# Disposable GitHub-hosted Windows load lab. No production/hosting/Drive access.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'nakteachertranthuan-hash/itexam-new' -or $env:GITHUB_REF -cne 'refs/heads/lab/itexam-combined-profile150' -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Disposable GitHub-hosted experimental branch only.'}
if(-not [string]::IsNullOrEmpty($env:CI_SCHEMA_TOKEN) -or -not [string]::IsNullOrEmpty($env:CI_RUNTIME_TOKEN)){throw 'Pinned artifact token must not be present in full lab step.'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if((& git -C $repo rev-parse HEAD).Trim() -cne $env:GITHUB_SHA){throw 'Checkout mismatch.'}
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-iis-load-lab'
if(Test-Path -LiteralPath $lab){throw 'Lab directory must be fresh.'}
$report=Join-Path $lab 'report';$site=Join-Path $lab 'site';$downloads=Join-Path $lab 'downloads'
New-Item -ItemType Directory -Path $report,$site,$downloads -Force|Out-Null
$pool='ITExamLoadLab';$db='ITExam_LoadTest_CI';$sqlPort=15433;$addr="tcp:127.0.0.1,$sqlPort"
$hostName='itexam-load.staging.example';$webPort=18443;$base="https://$($hostName):$webPort"
$stage='initialization';$script:detail='initialization';$script:proc=$null;$script:createdPool=$false;$script:createdSite=$false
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
 Need ($script:createdPool -and $script:createdSite -and $pool -ceq 'ITExamLoadLab') 'Only the owned disposable IIS resources may be inspected.'
 $manager=[Microsoft.Web.Administration.ServerManager]::new()
 try{
  $siteObj=$manager.Sites[$pool];$poolObj=$manager.ApplicationPools[$pool]
  Need ($null -ne $siteObj -and $null -ne $poolObj -and $siteObj.Name -ceq $pool -and $poolObj.Name -ceq $pool) 'Owned site/pool missing or mismatched.'
  $app=$siteObj.Applications['/'];Need ($null -ne $app -and $app.Path -ceq '/' -and $app.ApplicationPoolName -ceq $pool) 'Owned root application/pool mismatch.'
  $dir=$app.VirtualDirectories['/']
  Need ($null -ne $dir -and $dir.Path -ceq '/' -and [IO.Path]::GetFullPath($dir.PhysicalPath).TrimEnd('\') -ieq [IO.Path]::GetFullPath($site).TrimEnd('\')) 'Owned site physical root mismatch.'
  $bindings=@($siteObj.Bindings|ForEach-Object{$_})
  Need ($bindings.Count -eq 1 -and $bindings[0].Protocol -ceq 'https' -and $bindings[0].BindingInformation -ceq "127.0.0.1:$($webPort):$hostName") 'Owned binding mismatch.'
  $shutdown=[double]$poolObj.ProcessModel.ShutdownTimeLimit.TotalSeconds
  $startup=[double]$poolObj.ProcessModel.StartupTimeLimit.TotalSeconds
  Need ($shutdown -gt 0 -and $shutdown -le 110 -and $startup -gt 0 -and $startup -le 110) 'Owned worker shutdown/startup limit outside accepted bounds.'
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
 Need ($workerId -gt 0 -and $webSid) 'Owned worker identity scope unavailable.'
 $os=ReadExactOsProcess $workerId
 if($null -eq $os){return $null}
 Need ($os.proc.ProcessName -ieq 'w3wp') 'Owned MWA worker OS name mismatch.'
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
$script:clientPassword=$null;$script:webPassword=$null;$script:python=$null;$script:privateConfig=$null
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
 foreach($key in @('SystemRoot','WINDIR','ComSpec','TEMP','TMP','USERPROFILE','APPDATA','LOCALAPPDATA','PROGRAMDATA','ProgramFiles','ProgramFiles(x86)','SystemDrive','GITHUB_ACTIONS','RUNNER_ENVIRONMENT','RUNNER_OS','GITHUB_REPOSITORY','GITHUB_REF','GITHUB_EVENT_NAME')){
  $v=[Environment]::GetEnvironmentVariable($key,'Process');if($v){$psi.EnvironmentVariables[$key]=$v}
 }
 $psi.EnvironmentVariables['PATH']=(Join-Path $env:WINDIR 'System32')+';'+$env:WINDIR+';'+(Split-Path $script:python -Parent)
 $psi.EnvironmentVariables['PYTHONDONTWRITEBYTECODE']='1';$psi.EnvironmentVariables['ITEXAM_CI_SQL_AUTH']='1'
 $psi.EnvironmentVariables['ITEXAM_CI_SQL_LOGIN']=$login;$psi.EnvironmentVariables['ITEXAM_CI_SQL_PASSWORD']=$pw
 if($seed){Need ($login -ceq $script:clientLogin -and $env:LOADTEST_PASSWORD.Length -ge 12) 'Seed credential unavailable.';$psi.EnvironmentVariables['LOADTEST_PASSWORD']=$env:LOADTEST_PASSWORD}
 Need (-not $psi.Arguments.Contains($pw.Substring(4)) -and $psi.EnvironmentVariables['ITEXAM_CI_SQL_PASSWORD'] -ceq $pw -and $psi.EnvironmentVariables['ITEXAM_CI_SQL_LOGIN'] -ceq $login -and $psi.EnvironmentVariables['ITEXAM_CI_SQL_AUTH'] -ceq '1') 'Child credential scope mismatch.'
 foreach($forbidden in @('GITHUB_ENV','GITHUB_TOKEN','ACTIONS_RUNTIME_TOKEN','GOOGLE_APPLICATION_CREDENTIALS','K6_CLOUD_TOKEN','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){Need (-not $psi.EnvironmentVariables.ContainsKey($forbidden)) 'Forbidden inherited child variable.'}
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
  Need (-not $out.Contains($pw.Substring(4))) 'Unexpected credential in client output.'
  $script:detail='scoped child completed'
  return $out.Trim()
 }finally{if($child){$child.Dispose()};$psi.EnvironmentVariables.Clear()}
}
function SqlProof([string]$phase){
 foreach($login in @($script:clientLogin,$script:webLogin)){
  $pw=if($login -ceq $script:clientLogin){$script:clientPassword}else{$script:webPassword}
  $out=PythonProcess $login $pw @('-B',(Join-Path $repo 'loadtest\ci_sql_probe.py'))
  $script:detail='verify scoped SQL proof JSON'
  $r=$out|ConvertFrom-Json
  Need ($r.result -ceq 'PASS' -and $r.login -ceq $login -and $r.catalog -ceq $db -and $r.host -ceq '127.0.0.1' -and $r.auth -ceq 'SQL' -and $r.marker -ceq 'isolated-staging' -and $r.nonAdmin -eq $true -and $r.zeroExternalRows -eq $true -and $r.migrationCount -eq 42 -and $r.migrationIdsMatch -eq $true -and $r.schemaColumnsMatch -eq $true -and $r.stampCollationMatch -eq $true) 'Scoped SQL proof mismatch.'
  $out|Set-Content -LiteralPath (Join-Path $report "$phase-$login-proof.json") -Encoding UTF8
  Mark "PASS $phase $login SQL login, exact catalog, loopback, marker, 42 pinned migration IDs, schema metadata/stamp collation, non-admin, zero Drive rows."
  $script:detail='scoped SQL proof completed'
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
 $script:privateConfig=Join-Path $path 'connectionStrings.config';Remove-Item -LiteralPath $script:privateConfig -Force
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
# Only generated disposable site config. After scoped marker/42 exact IDs proof,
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
# Stop/drain only exact owned pool; retain the site binding for an actual session-recycle test.
function StopAndDrainOwnedPool($before,$initial){
 Need ($initial.site -ceq 'Started' -and $initial.pool -ceq 'Started' -and @($initial.ids).Count -eq 1 -and $initial.ids[0] -eq $before.id) 'Pre-stop owned worker changed.'
 $confirmed=ReadVerifiedOwnedWorker $before.id
 Need ($confirmed -and $confirmed.ticks -eq $before.ticks) 'Pre-stop owned worker OS identity changed.'
 $tracked=@{};$tracked["$($before.id):$($before.ticks)"]=$before
 Stop-WebAppPool -Name $pool -ErrorAction Stop
 $deadline=[DateTime]::UtcNow.AddSeconds([Math]::Ceiling($initial.shutdown)+5)
 do{
  $state=ReadOwnedIisState
  Need ($state.site -ceq 'Started' -and $state.shutdown -eq $initial.shutdown -and $state.startup -eq $initial.startup) 'Owned site or worker limits changed during stop.'
  foreach($workerId in @($state.ids)){
   $worker=ReadVerifiedOwnedWorker $workerId
   if($worker){$tracked["$($worker.id):$($worker.ticks)"]=$worker}
  }
  if($state.pool -ceq 'Stopped' -and @($state.ids).Count -eq 0 -and (TrackedOwnedWorkersExited $tracked)){
   Mark "PASS owned pool Stopped, fresh MWA worker count=0, tracked OS worker identities exited; shutdown limit=$($initial.shutdown)s plus 5s margin."
   return $tracked
  }
  Start-Sleep -Milliseconds 500
 }while([DateTime]::UtcNow -lt $deadline)
 throw 'Owned pool shutdown/drain did not converge within verified limit.'
}
function StartOwnedPoolAfterDrain($initial,$tracked){
 $state=ReadOwnedIisState
 Need ($state.site -ceq 'Started' -and $state.pool -ceq 'Stopped' -and @($state.ids).Count -eq 0 -and (TrackedOwnedWorkersExited $tracked)) 'Owned pool not proven drained before restart.'
 Start-WebAppPool -Name $pool -ErrorAction Stop
 $deadline=[DateTime]::UtcNow.AddSeconds([Math]::Ceiling($initial.startup)+5)
 do{
  $state=ReadOwnedIisState
  Need ($state.site -ceq 'Started' -and $state.shutdown -eq $initial.shutdown -and $state.startup -eq $initial.startup) 'Owned site or limits changed during start.'
  if($state.pool -ceq 'Started'){return}
  Start-Sleep -Milliseconds 500
 }while([DateTime]::UtcNow -lt $deadline)
 throw 'Owned pool start did not converge within verified limit.'
}
function VerifyRecycle1AckSession($fixture,[string]$line){
 Need ($line.StartsWith('ITEXAM_ACK ')) 'Expected first fixture ACK.'
 $ack=$line.Substring(11)|ConvertFrom-Json
 Need ($ack.prefix -ceq 'lt_recycle1' -and $ack.username -ceq 'lt_recycle1_s001' -and [int]$ack.examId -eq [int]$fixture.examId -and [string]$ack.attemptId -cmatch '^[1-9][0-9]{0,9}$' -and [string]$ack.questionId -cmatch '^[1-9][0-9]{0,9}$' -and [string]$ack.revision -cmatch '^[1-9][0-9]{0,18}$' -and $ack.selectedId -cin @('A','B')) 'Unexpected first ACK scope.'
 $out=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\ci_sql_probe.py'),'--recycle1',[string]$fixture.examId,[string]$ack.attemptId,[string]$ack.questionId,[string]$ack.revision,[string]$ack.selectedId)
 $gate=$out|ConvertFrom-Json
 Need ($gate.result -ceq 'PASS' -and $gate.login -ceq $script:clientLogin -and $gate.catalog -ceq $db -and $gate.host -ceq '127.0.0.1' -and $gate.auth -ceq 'SQL' -and $gate.marker -ceq 'isolated-staging' -and $gate.nonAdmin -eq $true -and $gate.zeroExternalRows -eq $true -and $gate.migrationCount -eq 42 -and $gate.migrationIdsMatch -eq $true -and $gate.schemaColumnsMatch -eq $true -and $gate.stampCollationMatch -eq $true -and $gate.recycle1SessionProof -eq $true -and $gate.activeFixtureSession -eq $true -and $gate.persistedSessionRows -ge 1 -and $gate.uniqueDoingAttempt -eq $true -and $gate.exactAckInSql -eq $true) 'Single-user positive login/session/ACK SQL gate rejected.'
 $out|Set-Content -LiteralPath (Join-Path $report 'recycle1-pre-recycle-gate.json') -Encoding UTF8
 Mark 'PASS one synthetic student login/protected Exam/first ACK + active SQL session + persisted session row + exact acknowledged answer; authorized own pool recycle.'
}
# Windows PowerShell 5.1 redirected Start-Process can return null ExitCode
# unless its real process Handle is retained while alive (PowerShell #5421).
# Verify the exact asynchronous method with exit 0 AND nonzero before lab setup.
function VerifyRedirectedNativeExitProof{
 $dummyDir=Join-Path $lab 'dummy-native-exit-proof'
 Need (-not (Test-Path -LiteralPath $dummyDir)) 'Dummy exit proof directory must be fresh.'
 New-Item -ItemType Directory -Path $dummyDir|Out-Null
 try{
  foreach($wanted in @(0,7)){
   $dummy=$null
   try{
    $dummy=Start-Process -FilePath $env:ComSpec -ArgumentList @('/d','/c',"exit $wanted") -PassThru -RedirectStandardOutput (Join-Path $dummyDir "dummy-$wanted.out") -RedirectStandardError (Join-Path $dummyDir "dummy-$wanted.err")
    Need ($null -ne $dummy) 'Dummy child unavailable.'
    $dummyHandle=$dummy.Handle
    Need ($null -ne $dummyHandle -and $dummyHandle -ne [IntPtr]::Zero) 'Dummy native process handle unavailable.'
    Need ($dummy.WaitForExit(5000)) 'Dummy child exceeded bounded wait.'
    $dummy.WaitForExit()
    Need $dummy.HasExited 'Dummy child not exited.'
    $actual=$dummy.ExitCode
    Need ($null -ne $actual -and $actual -is [int] -and $actual -eq $wanted) 'Dummy actual exit proof mismatch.'
    Mark "PASS redirected asynchronous native exit proof expected=$wanted actual=$actual."
   }finally{
    if($dummy){try{if(-not $dummy.HasExited){$dummy.Kill();[void]$dummy.WaitForExit(5000)}}finally{$dummy.Dispose()}}
   }
  }
 }finally{
  Remove-Item -LiteralPath $dummyDir -Recurse -Force -ErrorAction Stop
 }
 Need (-not (Test-Path -LiteralPath $dummyDir)) 'Dummy exit files not removed.'
 Mark 'PASS dummy exit 0 and nonzero verified; all dummy temp files removed.'
}
# Profiling only: local counters for the owned worker, SQL service and k6 process.
# No dumps, query texts, process arguments, thread stacks, HTTP probes or DMV grants.
function Read-ITExamProfileProcess([int]$targetId,[long]$startTicks){
 $p=Get-Process -Id $targetId -ErrorAction Stop
 try{
  Need ($p.StartTime.ToUniversalTime().Ticks -eq $startTicks -and -not $p.HasExited) 'Profile target identity changed.'
  return [ordered]@{cpuMs=[math]::Round($p.TotalProcessorTime.TotalMilliseconds,3);threads=$p.Threads.Count;workingBytes=$p.WorkingSet64;privateBytes=$p.PrivateMemorySize64;handles=$p.HandleCount}
 }finally{$p.Dispose()}
}
function Open-ITExamOwnedGcCounters([int]$workerId){
 $opened=New-Object 'System.Collections.Generic.List[System.Diagnostics.PerformanceCounter]'
 try{
  $category=[System.Diagnostics.PerformanceCounterCategory]::new('.NET CLR Memory')
  $matches=@()
  foreach($instance in @($category.GetInstanceNames()|Where-Object{$_ -match '^w3wp(?:#\d+)?$'})){
   $idCounter=[System.Diagnostics.PerformanceCounter]::new('.NET CLR Memory','Process ID',$instance,$true)
   try{if($idCounter.RawValue -eq $workerId){$matches+=@($instance)}}finally{$idCounter.Dispose()}
  }
  if($matches.Count -ne 1){return $null}
  foreach($counter in @('Process ID','% Time in GC','# Gen 0 Collections','# Gen 1 Collections','# Gen 2 Collections','# Bytes in all Heaps')){
   $c=[System.Diagnostics.PerformanceCounter]::new('.NET CLR Memory',$counter,$matches[0],$true)
   $opened.Add($c)
  }
  if($opened[0].RawValue -ne $workerId){foreach($c in $opened){$c.Dispose()};return $null}
  [void]$opened[1].NextValue()
  return ,$opened
 }catch{foreach($c in $opened){try{$c.Dispose()}catch{}};return $null}
}
function Wait-ITExamProfile150($nativeProcess,$worker,$sqlIdentity,$gcCounters){
 $timer=[Diagnostics.Stopwatch]::StartNew()
 $rows=New-Object 'System.Collections.Generic.List[object]'
 $k6Ticks=$nativeProcess.StartTime.ToUniversalTime().Ticks
 $logical=[Environment]::ProcessorCount
 $sampleWorkMs=0d;$nextGc=0d
 $gcAvailable=($null -ne $gcCounters);$gcCount=0;$gcInitial=$gcAvailable
 try{
  while(-not $nativeProcess.HasExited -and $timer.ElapsedMilliseconds -lt 330000){
   $work=[Diagnostics.Stopwatch]::StartNew();$now=[DateTime]::UtcNow
   $elapsed=$timer.ElapsedMilliseconds
   $w=Read-ITExamProfileProcess $worker.id $worker.ticks
   $q=Read-ITExamProfileProcess $sqlIdentity.id $sqlIdentity.ticks
   $k=$null
   if(-not $nativeProcess.HasExited){
    try{$k=Read-ITExamProfileProcess $nativeProcess.Id $k6Ticks}catch{if(-not $nativeProcess.HasExited){throw}}
   }
   $gc=$null
   if($gcAvailable -and $elapsed -ge $nextGc){
    $nextGc=$elapsed+1000
    try{
     if($gcCounters[0].RawValue -ne $worker.id){throw 'GC instance identity changed.'}
     $gc=[ordered]@{timePercent=[double]$gcCounters[1].NextValue();gen0=[long]$gcCounters[2].RawValue;gen1=[long]$gcCounters[3].RawValue;gen2=[long]$gcCounters[4].RawValue;heapBytes=[long]$gcCounters[5].RawValue}
     if($gcCounters[0].RawValue -ne $worker.id){throw 'GC instance identity changed during sample.'}
     $gcCount++
    }catch{$gc=$null;$gcAvailable=$false}
   }
   $work.Stop();$sampleWorkMs+=$work.Elapsed.TotalMilliseconds
   $rows.Add([ordered]@{utc=$now.ToString('o');elapsedMs=$elapsed;worker=$w;sql=$q;k6=$k;gc=$gc;sampleWorkMs=[math]::Round($work.Elapsed.TotalMilliseconds,3)})
   Need ($rows.Count -le 1500) 'Profile sample bound exceeded.'
   $wait=[math]::Max(1,[int](250-$work.ElapsedMilliseconds))
   if($nativeProcess.WaitForExit($wait)){break}
  }
  Need $nativeProcess.HasExited 'k6 process exceeded bounded profile wait.'
  $after=OneOwnedWorker
  Need ($after.id -eq $worker.id -and $after.ticks -eq $worker.ticks) 'Profile IIS worker identity changed.'
  $svc=Get-CimInstance Win32_Service -Filter "Name='$service'" -ErrorAction Stop
  Need ($svc.Name -ceq $service -and $svc.State -ceq 'Running' -and [int]$svc.ProcessId -eq $sqlIdentity.id) 'Profile SQL service identity changed.'
  $finalSql=ReadExactOsProcess $sqlIdentity.id
  Need ($finalSql -and $finalSql.ticks -eq $sqlIdentity.ticks -and $finalSql.proc.Path -ieq $script:guardedPrograms['ITExamLoadLab-SQL']) 'Profile SQL process identity changed.'
  $finalSql.proc.Dispose()
  Need ($rows.Count -gt 0) 'Profile emitted no samples.'
  $rows|ForEach-Object{$_|ConvertTo-Json -Compress -Depth 5}|Set-Content -LiteralPath (Join-Path $report 'exam150-owned-process-samples.jsonl') -Encoding UTF8
  [ordered]@{sampleCount=$rows.Count;elapsedMs=$timer.ElapsedMilliseconds;logicalProcessors=$logical;sampleWorkMs=[math]::Round($sampleWorkMs,3);gcSamples=$gcCount;gcStatus=if($gcAvailable){'AVAILABLE'}elseif($gcInitial){'PARTIAL'}else{'UNAVAILABLE'};managedThreadpool='UNAVAILABLE';httpQueue='UNAVAILABLE';sqlDmv='OMITTED_NO_PRIVILEGE'}|ConvertTo-Json -Compress|Set-Content -LiteralPath (Join-Path $report 'exam150-profile-meta.json') -Encoding UTF8
  Mark "PASS owned 150 process samples=$($rows.Count); sampler work ms=$([math]::Round($sampleWorkMs,3)); GC samples=$gcCount; managed pool/HTTP queue unavailable; SQL DMV omitted."
 }finally{if($gcCounters){foreach($c in $gcCounters){try{$c.Dispose()}catch{}}}}
}
# k6 v1.3.0 --summary-export legacy booleans are *failed* (not ok):
# upstream internal/js/summary-wrapper.js oldFormatMetric.thresholds[name]=!threshold.ok
function Test-ITExamSubmitThresholdOnly($summaryObj){
 $m=$summaryObj.metrics
 if($null -eq $m){return $false}
 $expected=@{'fixture_failure'='rate==0';'http_req_duration{name:save}'='p(95)<1000';'http_req_duration{name:submit}'='p(95)<3000'}
 $seen=0
 foreach($metric in $m.PSObject.Properties){
  if($null -eq $metric.Value.thresholds){continue}
  if(-not $expected.ContainsKey($metric.Name)){return $false}
  $props=@($metric.Value.thresholds.PSObject.Properties)
  if($props.Count -ne 1 -or $props[0].Name -cne $expected[$metric.Name] -or $props[0].Value -isnot [bool]){return $false}
  if($props[0].Value -ne ($metric.Name -ceq 'http_req_duration{name:submit}')){return $false}
  $seen++
 }
 if($seen -ne 3){return $false}
 if($null -eq $m.iterations.count -or $m.iterations.count -ne 150 -or ($null -ne $m.dropped_iterations.count -and $m.dropped_iterations.count -ne 0)){return $false}
 if($null -eq $m.checks.fails -or $m.checks.fails -ne 0 -or $m.checks.passes -le 0 -or $m.checks.value -ne 1){return $false}
 if($null -eq $m.http_req_failed.value -or $m.http_req_failed.value -ne 0 -or $m.http_req_failed.passes -ne 0 -or $m.http_req_failed.fails -le 0){return $false}
 if($null -eq $m.fixture_failure.value -or $m.fixture_failure.value -ne 0 -or $m.fixture_failure.passes -ne 0 -or $m.fixture_failure.fails -le 0){return $false}
 $save=$m.'http_req_duration{name:save}'.'p(95)';$submit=$m.'http_req_duration{name:submit}'.'p(95)'
 if($null -eq $save -or $null -eq $submit -or $save -lt 0 -or $save -ge 1000 -or $submit -lt 3000){return $false}
 return $true
}

function Test-ITExamThresholdGuardPreflight{
 $dummy=@'
{"metrics":{"fixture_failure":{"value":0,"passes":0,"fails":150,"thresholds":{"rate==0":false}},"http_req_duration{name:save}":{"p(95)":50,"thresholds":{"p(95)<1000":false}},"http_req_duration{name:submit}":{"p(95)":3200,"thresholds":{"p(95)<3000":true}},"iterations":{"count":150},"checks":{"value":1,"passes":100,"fails":0},"http_req_failed":{"value":0,"passes":0,"fails":100}}}
'@
 $x=$dummy|ConvertFrom-Json;Need (Test-ITExamSubmitThresholdOnly $x) 'Threshold-only summary guard rejected exact dummy.'
 $x.metrics.iterations.count=149;Need (-not (Test-ITExamSubmitThresholdOnly $x)) 'Threshold guard accepted incomplete dummy.'
 $x=$dummy|ConvertFrom-Json;$x.metrics.checks.fails=1;Need (-not (Test-ITExamSubmitThresholdOnly $x)) 'Threshold guard accepted failed check dummy.'
 $x=$dummy|ConvertFrom-Json;$x.metrics.'http_req_duration{name:save}'.thresholds.'p(95)<1000'=$true;Need (-not (Test-ITExamSubmitThresholdOnly $x)) 'Threshold guard accepted failed save SLA dummy.'
 $x=$dummy|ConvertFrom-Json;$x.metrics.'http_req_duration{name:submit}'.thresholds.'p(95)<3000'=$false;Need (-not (Test-ITExamSubmitThresholdOnly $x)) 'Threshold guard accepted no native threshold failure dummy.'
 Mark 'PASS exact k6 legacy threshold-only summary positive and negative dummy guards.'
}

# Candidate runtime comes ONLY from independently pinned artifact. No checkout bin/runtime build.
function Copy-ITExamVerifiedCandidateOverlay{
 $candidateRoot=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-ci-pinned-runtime'
 $manifest=Join-Path $candidateRoot 'manifest.json'
 $payload=Join-Path $candidateRoot 'site-overlay'
 Need ((Test-Path -LiteralPath $manifest -PathType Leaf) -and (Test-Path -LiteralPath $payload -PathType Container) -and @(Get-ChildItem -LiteralPath $candidateRoot -Force).Count -eq 2) 'Verified candidate staging missing or contaminated.'
 Need ((Get-Item -LiteralPath $manifest).Length -eq 99396 -and (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToLowerInvariant() -ceq '4193948f3e4a452d5a2e9df0d1db998c32acefc64cb96324d140981432828f7c') 'Candidate manifest pin failed.'
 $parsed=Get-Content -LiteralPath $manifest -Raw -Encoding UTF8|ConvertFrom-Json
 Need ($parsed.source_commit -ceq '9e38ed7f3d2efc25d0a382beafcefce08198717f' -and $parsed.source_tree_verified_baseline -ceq $parsed.source_commit -and [string]$parsed.run_id -ceq '51914941602' -and [string]$parsed.run_attempt -ceq '1' -and $parsed.overlay_file_count -eq 356 -and @($parsed.files).Count -eq 364) 'Candidate manifest provenance failed.'
 $records=@($parsed.files|Where-Object{$_.path -clike 'site-overlay/*'})
 Need ($records.Count -eq 356 -and @($records.path|Sort-Object -Unique).Count -eq 356 -and @(Get-ChildItem -LiteralPath $payload -Recurse -File -Force).Count -eq 356 -and @(Get-ChildItem -LiteralPath $payload -Recurse -Force|Where-Object{$_.Attributes -band [IO.FileAttributes]::ReparsePoint}).Count -eq 0) 'Candidate staging file set or link mismatch.'
 Need (@(Get-ChildItem -LiteralPath $site -Force).Count -eq 0) 'Candidate site must be empty.'
 foreach($rec in $records){
  $relative=([string]$rec.path).Substring(13)
  Need ($relative -cmatch '^(?:(?:bin|Views|Content|Scripts)/.+|Global\.asax|favicon\.ico)$' -and $relative -notmatch '(^|/)(?:\.|\.\.)(?:/|$)|//|[ .](?:/|$)|(^|/)(?:App_Data|AppSettings\.config|connectionStrings\.config|machineKey\.config|Web\.config|key_SA\.json)(?:/|$)') 'Candidate runtime path refused.'
  $from=Join-Path $payload $relative.Replace('/','\')
  $target=Join-Path $site $relative.Replace('/','\')
  Need ((Test-Path -LiteralPath $from -PathType Leaf) -and (Get-Item -LiteralPath $from).Length -eq [long]$rec.bytes -and (Get-FileHash -LiteralPath $from -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $rec.sha256 -and -not (Test-Path -LiteralPath $target)) 'Candidate runtime staged file hash or destination mismatch.'
  New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force|Out-Null
  Copy-Item -LiteralPath $from -Destination $target
  Need ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $rec.sha256) 'Candidate runtime copied hash mismatch.'
 }
 Need (@(Get-ChildItem -LiteralPath $site -Recurse -File -Force).Count -eq 356) 'Runtime copied file count mismatch.'
 # Overlay intentionally excludes configs and one static logo. These three source objects
 # are exactly identical in reviewed candidate/schema source and current tool-only branch.
 $objects=@{'Web.config'='66151bab7037846c5965609bbfba46bc9e098085';'Views/Web.config'='cd6c32f49b1ef2016afeb075aea26589584c56eb';'Resources/logo.png'='d05b91b91d43e6d5af77ffda428df39537f46486'}
 foreach($name in $objects.Keys){
  $from=Join-Path $repo $name.Replace('/','\');$target=Join-Path $site $name.Replace('/','\')
  Need ((Test-Path -LiteralPath $from -PathType Leaf) -and -not (Test-Path -LiteralPath $target)) 'Exact supplemental config/static path mismatch.'
  $obj=(& git -C $repo hash-object "--path=$name" -- $from).Trim()
  Need ($LASTEXITCODE -eq 0 -and $obj -ceq $objects[$name]) 'Supplemental source object pin mismatch.'
  New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force|Out-Null
  Copy-Item -LiteralPath $from -Destination $target
  Need ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ceq (Get-FileHash -LiteralPath $from -Algorithm SHA256).Hash) 'Supplemental copied bytes mismatch.'
 }
 Need (@(Get-ChildItem -LiteralPath $site -Recurse -File -Force).Count -eq 359) 'Candidate runtime and supplemental file set mismatch.'
 Assert-ITExamCandidateDll
 Mark 'PASS exact candidate runtime 356 overlay files rehashed before/after copy, three identical pinned config/static files only, no checkout bin or rebuild.'
}
function Assert-ITExamCandidateDll{
 $dll=Join-Path $site 'bin\itexam-v2.dll'
 Need ((Test-Path -LiteralPath $dll -PathType Leaf) -and (Get-Item -LiteralPath $dll).Length -eq 3050496 -and (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant() -ceq '1ffd7e254d3a14dc550b0acf2670c97049811d10731b0348a6cf33e3e38e0c5a') 'Exact candidate runtime DLL pin failed.'
}

function Invoke-ITExamLoadTier($label,$students,[bool]$recycle=$false){
 Assert-ITExamCandidateDll
 VerifyNetworkIsolation
 $seed=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\seed.py'),'--database',$db,'--port',[string]$sqlPort,'--run',$label,'--students',[string]$students) $true
 $f=$seed|ConvertFrom-Json
 Need ($f.QA_PREFIX -ceq "lt_$label" -and [int]$f.STUDENTS -eq $students -and [int]$f.examId -gt 0) 'Unexpected fixture.'
 $env:STAGING_HOSTS=$hostName;$env:TARGET_URL=$base;$env:QA_PREFIX=$f.QA_PREFIX;$env:STUDENTS=[string]$students
 $env:EXAM_ID=[string]$f.examId;$env:MODE='exam';$env:LOGIN_WINDOW_SECONDS='90';$env:WORK_SECONDS='120'
 $env:SAVE_EVERY_SECONDS=if($recycle){'15'}else{'5'}
 $env:K6_NO_USAGE_REPORT='true';$env:K6_INSECURE_SKIP_TLS_VERIFY='false'
 $evidence=Join-Path $report "$label-evidence.log";$summary=Join-Path $report "$label-summary.json"
 $arguments=@('run','--log-format=raw','--console-output',('"'+$evidence+'"'),'--summary-export',('"'+$summary+'"'),'"--summary-trend-stats=avg,min,med,max,p(90),p(95),p(99)"','"loadtest/exam.js"')
 $profile=($label -ceq 'exam150' -and $students -eq 150 -and -not $recycle)
 $gcCounters=$null;$profileWorker=$null;$profileSql=$null
 if($profile){
  VerifyNetworkIsolation
  $profileWorker=OneOwnedWorker
  $sqlSvc=Get-CimInstance Win32_Service -Filter "Name='$service'" -ErrorAction Stop
  Need ($sqlSvc.Name -ceq $service -and $sqlSvc.State -ceq 'Running' -and [int]$sqlSvc.ProcessId -eq $sqlpid) 'Profile SQL service scope mismatch.'
  $os=ReadExactOsProcess $sqlpid
  Need ($os -and $os.proc.Path -ieq $script:guardedPrograms['ITExamLoadLab-SQL'] -and $os.proc.ProcessName -ceq 'sqlservr') 'Profile SQL executable scope mismatch.'
  $profileSql=[pscustomobject]@{id=$sqlpid;ticks=$os.ticks};$os.proc.Dispose()
  $gcCounters=Open-ITExamOwnedGcCounters $profileWorker.id
  Mark 'Profile150 exact owned worker and local SQL service verified; optional CLR counters only if PID-proven.'
 }
 Mark "START $label with $students ordinary exam VUs."
 $script:proc=Start-Process -FilePath $script:k6 -ArgumentList $arguments -PassThru -RedirectStandardOutput (Join-Path $report "$label-stdout.log") -RedirectStandardError (Join-Path $report "$label-stderr.log")
 Need ($null -ne $script:proc) 'k6 child unavailable.'
 $k6NativeHandle=$script:proc.Handle
 Need ($null -ne $k6NativeHandle -and $k6NativeHandle -ne [IntPtr]::Zero) 'k6 native process handle unavailable.'
 if($recycle){
  $deadline=[DateTime]::UtcNow.AddSeconds(135);$acked=$false
  while([DateTime]::UtcNow -lt $deadline -and -not $script:proc.HasExited){
   if((Test-Path -LiteralPath $evidence) -and (Select-String -LiteralPath $evidence -Pattern 'ITEXAM_ACK ' -Quiet)){$acked=$true;break};Start-Sleep -Milliseconds 200
  }
  Need $acked 'No autosave ACK before controlled IIS recycle.'
  $first=@(Get-Content -LiteralPath $evidence|Where-Object{$_.StartsWith('ITEXAM_ACK ')})
  Need ($first.Count -ge 1) 'First ACK disappeared.'
  VerifyRecycle1AckSession $f $first[0]
  VerifyNetworkIsolation
  Need ((Get-FileHash -LiteralPath (Join-Path $site 'Web.config') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $generatedWebHash) 'Generated Web.config changed before recycle.'
  $before=OneOwnedWorker
  $initial=ReadOwnedIisState
  $script:detail='controlled owned pool stop and native drain'
  $tracked=StopAndDrainOwnedPool $before $initial
  Need (-not $script:proc.HasExited) 'k6 exited before owned pool restart.'
  VerifyNetworkIsolation
  $script:detail='controlled owned pool start and native replacement'
  StartOwnedPoolAfterDrain $initial $tracked
  $warm=Invoke-WebRequest -UseBasicParsing -Uri "$base/Home/Privacy" -MaximumRedirection 0 -TimeoutSec 30
  Need ($warm.StatusCode -eq 200) 'Post-recycle warmup failed.'
  $after=OneOwnedWorker
  Need ($before.id -ne $after.id -and $after.ticks -gt $before.ticks -and (TrackedOwnedWorkersExited $tracked)) 'IIS replacement worker identity was not verified.'
  VerifyNetworkIsolation
  $acksAtReplacement=@(Select-String -LiteralPath $evidence -Pattern '^ITEXAM_ACK ').Count
  Mark "IIS controlled recycle: old PID $($before.id), new PID $($after.id); native MWA stopped/drained and restarted exact pool, replacement PID/start time and owner SID verified; pre-recycle ACK in SQL."
 }
 if($profile){Wait-ITExamProfile150 $script:proc $profileWorker $profileSql $gcCounters}
 else{Need ($script:proc.WaitForExit(330000)) 'k6 process exceeded bounded wait.'}
 $script:proc.WaitForExit()
 Need $script:proc.HasExited 'k6 child not exited after wait.'
 $exit=$script:proc.ExitCode
 Assert-ITExamCandidateDll
 Need ($null -ne $exit -and $exit -is [int]) 'Actual k6 exit code unavailable; no success inference.'
 Mark "$label verified actual k6 native exit=$exit."
 Need (Test-Path -LiteralPath $summary) 'k6 summary not produced.'
 $s=Get-Content -LiteralPath $summary -Raw|ConvertFrom-Json
 $save=$s.metrics.'http_req_duration{name:save}'.'p(95)';$submit=$s.metrics.'http_req_duration{name:submit}'.'p(95)'
 if($null -eq $save){$save=$s.metrics.'http_req_duration{name:save}'.values.'p(95)'};if($null -eq $submit){$submit=$s.metrics.'http_req_duration{name:submit}'.values.'p(95)'}
 Mark "$label exit=$exit; p95 save=$save ms, submit=$submit ms; co-located synthetic lab only."
 $thresholdOnly=($profile -and $exit -eq 99 -and (Test-ITExamSubmitThresholdOnly $s))
 Need ($exit -eq 0 -or $thresholdOnly) "k6 failed tier $label; subsequent tiers NOT RUN."
 if($thresholdOnly){
  Mark 'FAIL exam150 submit SLA native exit99; all other summary gates PASS; read-only reconciliation only, no next tier.'
  VerifyNetworkIsolation
  Need ((Get-FileHash -LiteralPath (Join-Path $site 'Web.config') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $generatedWebHash) 'Generated Web.config changed before threshold-only reconciliation.'
  SqlProof 'exam150-post-threshold'
  VerifyNetworkIsolation
 }
 $script:proc.Dispose();$script:proc=$null;$k6NativeHandle=$null
 try{
  $r=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\reconcile.py'),'--database',$db,'--port',[string]$sqlPort,'--prefix',[string]$f.QA_PREFIX,'--exam-id',[string]$f.examId,'--students',[string]$students,'--mode','exam','--evidence',$evidence)
 }catch{
  if($thresholdOnly){Mark 'FAIL exam150 submit SLA (exit99); SQL integrity FAIL or unverified; no next tier.'}
  throw
 }
 $r|Set-Content -LiteralPath (Join-Path $report "$label-reconciliation.json") -Encoding UTF8
 Need (($r|ConvertFrom-Json).result -ceq 'PASS') "SQL reconciliation failed: $label."
 if($thresholdOnly){Mark 'FAIL exam150 submit SLA native exit99; independent read-only SQL integrity PASS. No next tier.';throw '150 submit SLA failed; independent reconciliation does not change the native failure.'}
 if($recycle){Need (@(Select-String -LiteralPath $evidence -Pattern '^ITEXAM_ACK ').Count -gt $acksAtReplacement) 'No ACK after confirmed replacement worker.';Mark 'PASS post-replacement ACK and complete SQL reconciliation; controlled ordinary-exam session recycle, not Drive worker recovery.'}
 Mark "PASS $label k6 plus SQL reconciliation."
}
try{
 Set-Location $repo;Add-Type -AssemblyName System.Data
 $stage='upfront custom function dispatch guard';$script:detail='PS command resolution';Assert-ITExamLabFunctionResolution 'upfront';Test-ITExamThresholdGuardPreflight;$script:detail='dispatch guard completed'
 $stage='upfront redirected async native exit proof';$script:detail='dummy exit 0 and nonzero';VerifyRedirectedNativeExitProof;$script:detail='exit proof completed'
 $stage='upfront credential-free canonical builder guard';$script:detail='dummy roundtrip';VerifyDummyBuilder;$script:detail='guard completed'
 Need ((Get-PSDrive -Name C).Free -ge 8GB) 'Insufficient system drive space (8 GiB minimum).'
 foreach($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH','GOOGLE_APPLICATION_CREDENTIALS','K6_CLOUD_TOKEN','K6_CLOUD_STACK_ID','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){[Environment]::SetEnvironmentVariable($key,$null,'Process')}
 $stage='offline guard tests (candidate runtime independently built/verified)'
 Native 'node.exe' @('loadtest/test_staging.mjs');Native 'python.exe' @('-B','loadtest/test_reconcile.py');Native 'python.exe' @('-B','loadtest/test_ci_sql_auth.py')
 Mark 'PASS offline guard tests; candidate Release/Razor build and 1031 tests pinned in prior independent CI, no checkout runtime rebuild.'
 $stage='consume pinned static 0-to-42 SQL (no LocalDB generator)'
 $pinned=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-ci-pinned-schema'
 Need (Test-Path -LiteralPath $pinned -PathType Container) 'Verified pinned schema directory missing.'
 $schema=Join-Path $pinned 'full-schema-REVIEW-ONLY.sql';$ids=Join-Path $pinned 'migration-ids.txt';$manifest=Join-Path $pinned 'manifest.json'
 Need (@(Get-ChildItem -LiteralPath $pinned -Force).Count -eq 3 -and (Test-Path -LiteralPath $schema -PathType Leaf) -and (Test-Path -LiteralPath $ids -PathType Leaf) -and (Test-Path -LiteralPath $manifest -PathType Leaf)) 'Expected only three static pinned files.'
 Need ((Get-Item -LiteralPath $schema).Length -eq 1286378 -and (Get-FileHash -LiteralPath $schema -Algorithm SHA256).Hash.ToLowerInvariant() -ceq '6394825c0bbef62eb02bc1ac0fd6c17657106cbb03950a597f9c6bf3f52b3dba' -and (Get-FileHash -LiteralPath $ids -Algorithm SHA256).Hash.ToLowerInvariant() -ceq 'bd7bc2f77733ef72beb395f8dfe90ed8b2986a93132b7d96fcd0cb3af6f67388' -and (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToLowerInvariant() -ceq 'e1f3609a8cea81e2bd2f387aad7f63cf0ea682f8e16e45aac00042bc6373235d') 'Static schema/IDs/manifest hash mismatch.'
 $raw=Get-Content -LiteralPath $schema -Raw -Encoding UTF8;$idList=@(Get-Content -LiteralPath $ids -Encoding UTF8)
 Need ($idList.Count -eq 42 -and @($idList|Sort-Object -Unique).Count -eq 42 -and $idList[0] -ceq '202611130411486_InitialItExamV2Schema' -and $idList[-1] -ceq '202612250000000_AddExamResultPolicyAndAnswerRevision' -and @($idList|Where-Object{$_ -cnotmatch '^[0-9]{15}_[A-Za-z0-9_]+$' -or -not $raw.Contains($_)}).Count -eq 0) 'Unexpected migration IDs.'
 Need ($raw -notmatch '(?im)^\s*(USE\s+|(?:CREATE|DROP|ALTER)\s+(?:DATABASE|LOGIN|CREDENTIAL|SERVER ROLE|ENDPOINT)\b|BACKUP\s+|RESTORE\s+|:|!|GO\s+[0-9]+)|xp_cmdshell|sp_execute_external_script|OPENROWSET\s*\(|OPENQUERY\s*\(|sp_addlinkedserver|sp_configure|nhtuymh5_|file://|[A-Za-z]:\\') 'Unsafe pinned schema content.'
 Need ($raw -notmatch '(?i)\b(STRING_AGG|TRANSLATE|CONCAT_WS|TRIM)\s*\(|CREATE\s+OR\s+ALTER') 'SQL 2016 compatibility review required.'
 Mark 'PASS verified pinned static schema/manifest/42 IDs and safety checks; no LocalDB generator or artifact executable.'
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
  Exec $master 'CREATE DATABASE [ITExam_LoadTest_CI]';Exec $master 'ALTER DATABASE [ITExam_LoadTest_CI] SET COMPATIBILITY_LEVEL=130'
  $master.ChangeDatabase($db);[void](Scope $master $db)
  $t=Query $master "SELECT COUNT(*) AS UserTables FROM sys.tables WHERE is_ms_shipped=0"
  Need ([int]$t.Rows[0].UserTables -eq 0) 'Fixture catalog must be empty before static SQL.'
  Exec $master "EXEC sys.sp_addextendedproperty @name=N'ITExam.LoadTest',@value=N'isolated-staging'"
  $t=Query $master "SELECT CONVERT(varchar(32),value) AS Marker FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest'"
  Need ($t.Rows.Count -eq 1 -and $t.Rows[0].Marker -ceq 'isolated-staging') 'Fresh catalog marker verification failed.'
  Mark 'PASS fresh empty loopback marker catalog before static schema execution.'
  # EF generator outputs ordinary GO-separated batches; no sqlcmd commands, includes or remote execution.
  Need ($raw -notmatch '(?im)^\s*[:!]|^\s*GO\s+[0-9]+') 'Unexpected SQL batch directive.'
  foreach($batch in [regex]::Split($raw,'(?im)^[ \t]*GO[ \t]*(?:--[^\r\n]*)?\r?$')){if(-not [string]::IsNullOrWhiteSpace($batch)){Exec $master $batch}}
  $t=Query $master "SELECT COUNT(*) AS Migrations FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration'"
  Need ([int]$t.Rows[0].Migrations -eq 42) 'Schema migration count not 42.'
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
  Mark 'PASS fresh marker DB, 42 migrations, session schema and two non-admin scoped SQL logins; sa disabled.'
 }finally{$master.Dispose()}
 $stage='enable mixed mode in exact disposable SQL Express instance'
 $sqlRoot="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer"
 Need ((Get-ItemProperty -LiteralPath $sqlRoot).LoginMode -eq 1) 'Expected Windows-only initial mode.'
 Set-ItemProperty -LiteralPath $sqlRoot -Name LoginMode -Value 2
 Restart-Service -Name $service -Force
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
 if(-not ('Microsoft.Web.Administration.ServerManager' -as [type])){Add-Type -Path (Join-Path $env:WINDIR 'System32\inetsrv\Microsoft.Web.Administration.dll')}
 Need (-not (Test-Path "IIS:\AppPools\$pool") -and -not (Test-Path "IIS:\Sites\$pool")) 'Existing lab pool/site.'
 Copy-ITExamVerifiedCandidateOverlay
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
 $stage='configure private web SQL auth and pre-isolation proof'
 $script:python=(Get-Command python.exe -ErrorAction Stop).Source
 $webSid=PrivateWebConfig
 Need ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped' -and -not (Test-Path "IIS:\Sites\$pool")) 'Site/pool must remain stopped or absent before firewall.'
 SqlProof 'pre-block'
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
 Mark 'PASS full IIS HTTPS login and isolated zero-Drive fixture.'
 Need ((Get-FileHash -LiteralPath (Join-Path $site 'Web.config') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $generatedWebHash) 'Generated Web.config changed after boot.'
 $b=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();try{$rng.GetBytes($b)}finally{$rng.Dispose()}
 $env:LOADTEST_PASSWORD='QA!' + [Convert]::ToBase64String($b);Write-Output "::add-mask::$env:LOADTEST_PASSWORD"
 $stage='verify pre-load function dispatch after module imports';$script:detail='PS command resolution';Assert-ITExamLabFunctionResolution 'pre-load';$script:detail='dispatch guard completed'
 $stage='one ordinary exam controlled IIS recycle';Invoke-ITExamLoadTier 'recycle1' 1 $true
 foreach($tier in @(30,100,150)){$stage="ordinary exam load $tier";Invoke-ITExamLoadTier "exam$tier" $tier}
 Mark 'PASS lab tiers + ordinary session recycle. Actual Plesk/Drive/production capacity NOT RUN.'
}catch{
 $kind=$_.Exception.GetType().Name;$line=$_.InvocationInfo.ScriptLineNumber;$inner=$_.Exception.InnerException;$innerType=if($inner){$inner.GetType().Name}else{'None'}
 Mark "STOP stage=$stage; detail=$script:detail; later tiers NOT RUN. Line=$line; errorType=$kind; innerType=$innerType."
 throw 'Disposable lab stopped; sensitive exception details suppressed. See stage report.'
}finally{
 [Environment]::SetEnvironmentVariable('LOADTEST_PASSWORD',$null,'Process')
 if($script:proc){try{if(-not $script:proc.HasExited){$script:proc.Kill()};$script:proc.Dispose()}catch{}}
 if($script:createdSite){try{Stop-WebSite -Name $pool -ErrorAction Stop}catch{}}
 if($script:createdPool){try{Stop-WebAppPool -Name $pool -ErrorAction Stop}catch{}}
 if($script:privateConfig -and (Test-Path -LiteralPath $script:privateConfig)){Remove-Item -LiteralPath $script:privateConfig -Force -ErrorAction SilentlyContinue}
 if($service -and (Get-Service -Name $service -ErrorAction SilentlyContinue)){try{Stop-Service -Name $service -Force -ErrorAction Stop}catch{}}
 $data=Join-Path $site 'App_Data';if(Test-Path -LiteralPath $data){Get-ChildItem -LiteralPath $data -Filter 'itexam-load-metrics.jsonl*' -File -ErrorAction SilentlyContinue|Copy-Item -Destination $report -ErrorAction Continue}
 # Prevent accidental secret publication even in synthetic process evidence files.
 foreach($f in @(Get-ChildItem -LiteralPath $report -File)){try{$content=Get-Content -LiteralPath $f.FullName -Raw;foreach($secret in @($script:clientPassword,$script:webPassword)){if($secret -and $content -and ($content.Contains($secret) -or $content.Contains($secret.Substring(4)))){Remove-Item -LiteralPath $f.FullName -Force;break}}}catch{Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue}}
 $script:clientPassword=$null;$script:webPassword=$null
 # Only synthetic metrics, ACK logs and summaries. Never upload config, keys, DB files, or certificate.
 # Hosted VM is destroyed automatically; never touch any user or hosting machine.
}
