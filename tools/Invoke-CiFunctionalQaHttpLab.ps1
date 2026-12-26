# One disposable GitHub-hosted local functional QA HTTP lab, never a deploy.
$ErrorActionPreference='Stop'
$expectedRef='refs/heads/lab/functional-qa-http-precisely-20261226'
$runtimeSha='340e87176526c82b0ee2c06e71f707ecdf97132b'
$artifactRun='51909402120';$artifactId='17895964636'
$zipSha='67aa6b199b00c928c39e1d95722196c01fa35a7789d9767208eed06ee986c3ed'
$manifestSha='de250e1abcd68b0c739bc86186eec502fde46912ee1b39cfffff30ad742a0d99'
$dllSha='34628678172d03f1760de6cfc89d6bafe011d00f0712a5cd9e0f76eb02ac101f'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY_ID -cne '1471092931' -or $env:GITHUB_REF -cne $expectedRef -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Exact disposable hosted runner/ref only.'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if((& git -C $repo rev-parse HEAD).Trim() -cne $env:GITHUB_SHA -or (& git -C $repo rev-parse HEAD^).Trim() -cne $runtimeSha){throw 'Exact runtime parent required.'}
$changed=@(& git -C $repo diff --name-only HEAD^ HEAD|Sort-Object)
$expectedChanged=@(@('.github/workflows/itexam-functional-qa-http-lab.yml','tools/Invoke-CiFunctionalQaHttpLab.ps1','tools/qa_functional_http_probe.py')|Sort-Object)
if(($changed -join '|') -cne ($expectedChanged -join '|')){throw 'Only exact lab files allowed.'}
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-functional-http-lab'
if(Test-Path -LiteralPath $lab){throw 'Lab directory must be fresh.'}
$report=Join-Path $lab 'report';$site=Join-Path $lab 'site';$downloads=Join-Path $lab 'downloads';$artifact=Join-Path $lab 'artifact'
New-Item -ItemType Directory -Path $report,$site,$downloads,$artifact|Out-Null
$pool='ITExamFunctionalHttpLab';$db='ITExam_FunctionalHttp_CI';$sqlPort=15433;$addr="tcp:127.0.0.1,$sqlPort"
$hostName='qa-functional-fixture.invalid';$webPort=443
$script:clientLogin='FunctionalFixtureClient';$script:webLogin='FunctionalFixtureWeb'
$stage='initialization';$service=$null;$client=$null;$child=$null;$watchdog=$null;$cert=$null;$webPassword=$null;$clientPassword=$null;$fixturePassword=$null;$accessKey=$null;$manifest=$null
$createdSite=$false;$createdPool=$false;$activeStart=$null;$fixtureId=0;$runId=$null;$markerCreated=$false;$username=$null
$script:ownedWorkers=@{};$script:webSidValue=$null;$script:shutdownLimit=$null;$script:mwaReady=$false;$script:workerIdentityUncertain=$false
function Need($ok,$message){if(-not $ok){throw $message}}
function NeedCode($ok,[string]$code){if(-not $ok){Mark "STOP guard=$code";throw 'Scoped lab preflight guard failed.'}}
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

function Hash($path){return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
function RandomBytes([int]$size){$b=New-Object byte[] $size;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();try{$rng.GetBytes($b);return ,$b}finally{$rng.Dispose()}}
function Hex([byte[]]$bytes){return [BitConverter]::ToString($bytes).Replace('-','').ToLowerInvariant()}
function Digest([byte[]]$bytes){$sha=[Security.Cryptography.SHA256]::Create();try{return Hex ($sha.ComputeHash($bytes))}finally{$sha.Dispose()}}
function Password{return 'Qa!9'+(Hex (RandomBytes 32)).ToUpperInvariant()}
function CreateSqlLogin($master,[string]$name,[string]$pw){
 Need ($name -cin @($script:clientLogin,$script:webLogin) -and $pw -cmatch '^Qa!9[A-F0-9]{64}$') 'Unexpected credential scope.'
 try{Exec $master "CREATE LOGIN [$name] WITH PASSWORD=N'$pw', DEFAULT_DATABASE=[$db], CHECK_POLICY=ON, CHECK_EXPIRATION=OFF; DENY VIEW ANY DATABASE TO [$name];"}catch{throw 'Scoped SQL login creation failed; details suppressed.'}
}
function BuildConnection([string]$login,[string]$pw){
 Need ($login -cin @($script:clientLogin,$script:webLogin) -and $pw -cmatch '^Qa!9[A-F0-9]{64}$' -and $addr -ceq 'tcp:127.0.0.1,15433') 'Unexpected SQL scope.'
 $b=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
 try{
  $b['Data Source']=$addr;$b['Initial Catalog']=$db;$b['Integrated Security']=$false;$b['User ID']=$login;$b['Password']=$pw
  $b['Encrypt']=$true;$b['TrustServerCertificate']=$true;$b['MultipleActiveResultSets']=$true;$b['Persist Security Info']=$false;$b['Pooling']=$false;$b['Connect Timeout']=8
  return $b.PSBase.ConnectionString
 }finally{$b['Password']=''}
}
function OpenScoped([string]$login,[string]$pw){
 $c=[System.Data.SqlClient.SqlConnection]::new((BuildConnection $login $pw));try{
  $c.Open();[void](Scope $c $db)
  $t=Query $c "SELECT DB_NAME() AS Catalog,USER_NAME() AS DbUser,ORIGINAL_LOGIN() AS OriginalLogin,SUSER_SNAME() AS EffectiveLogin,CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) AS ServerName,CONVERT(varchar(16),CONNECTIONPROPERTY('auth_scheme')) AS AuthScheme,IS_SRVROLEMEMBER('sysadmin') AS Admin,HAS_PERMS_BY_NAME('dbo.QaFunctionalRunMarker','OBJECT','SELECT') AS MarkerRead,HAS_PERMS_BY_NAME('dbo.QaFunctionalRunMarker','OBJECT','UPDATE') AS MarkerWrite"
  Need ($t.Rows.Count -eq 1 -and $t.Rows[0].Catalog -ceq $db -and $t.Rows[0].DbUser -ceq $login -and $t.Rows[0].OriginalLogin -ceq $login -and $t.Rows[0].EffectiveLogin -ceq $login -and $t.Rows[0].ServerName -ceq $script:serverName -and $t.Rows[0].AuthScheme -ceq 'SQL' -and [int]$t.Rows[0].Admin -eq 0 -and [int]$t.Rows[0].MarkerRead -eq 1) 'Scoped SQL identity failure.'
  if($login -ceq $script:webLogin){Need ([int]$t.Rows[0].MarkerWrite -eq 0) 'Web marker must be read-only.'}
  return ,$c
 }catch{$c.Dispose();throw}
}
function ParamExec($c,[string]$sql,[hashtable]$values,[switch]$Scalar){
 $cmd=$c.CreateCommand();try{$cmd.CommandText=$sql;$cmd.CommandTimeout=30;foreach($pair in $values.GetEnumerator()){[void]$cmd.Parameters.AddWithValue($pair.Key,$pair.Value)}
 if($Scalar){return $cmd.ExecuteScalar()}else{Need ($cmd.ExecuteNonQuery() -eq 1) 'Expected one scoped row.'}}finally{$cmd.Dispose()}
}
function FetchArtifact{
 Add-Type -AssemblyName System.Net.Http
 $token=$env:LAB_ARTIFACT_TOKEN
 Need (-not [string]::IsNullOrWhiteSpace($token)) 'Read-only artifact token missing.'
 $handler=[Net.Http.HttpClientHandler]::new();$handler.AllowAutoRedirect=$false
 $http=[Net.Http.HttpClient]::new($handler);$http.Timeout=[TimeSpan]::FromSeconds(120)
 try{
  $url="https://api.github.com/repos/$($env:GITHUB_REPOSITORY)/actions/artifacts/$artifactId/zip"
  $request=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,$url)
  $request.Headers.Authorization=[Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$token)
  $request.Headers.UserAgent.ParseAdd('ITExam-FunctionalFixture')
  $resp=$http.SendAsync($request).GetAwaiter().GetResult()
  try{Need ([int]$resp.StatusCode -eq 302 -and $resp.Headers.Location.IsAbsoluteUri) 'Expected artifact redirect.'
   $redirect=$resp.Headers.Location
   Need ($redirect.Scheme -ceq 'https' -and ($redirect.Host.EndsWith('.blob.core.windows.net') -or $redirect.Host.EndsWith('.actions.githubusercontent.com'))) 'Artifact storage scope rejected.'
   $retry=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,$redirect)
   $blob=$http.SendAsync($retry).GetAwaiter().GetResult()
   try{Need ($blob.IsSuccessStatusCode) 'Artifact download failed.';$bytes=$blob.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();Need ($bytes.Length -eq 21557193) 'Artifact size mismatch.'
    $zip=Join-Path $downloads 'exact-runtime.zip';[IO.File]::WriteAllBytes($zip,$bytes)
   }finally{$blob.Dispose();$retry.Dispose();$bytes=$null}
  }finally{$resp.Dispose();$request.Dispose()}
 }finally{$http.Dispose();$handler.Dispose();$token=$null;[Environment]::SetEnvironmentVariable('LAB_ARTIFACT_TOKEN',$null,'Process')}
 Need ((Hash $zip) -ceq $zipSha) 'Artifact ZIP SHA mismatch.'
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $archive=[IO.Compression.ZipFile]::OpenRead($zip)
 try{
  $names=@{}
  foreach($item in $archive.Entries){
   $name=$item.FullName
   Need ($name -notmatch '(^/|\\|(^|/)\.\.?(/|$)|:)' -and -not $names.ContainsKey($name)) 'Unsafe/duplicate ZIP path.'
   $names[$name]=$true
  }
 }finally{$archive.Dispose()}
 [IO.Compression.ZipFile]::ExtractToDirectory($zip,$artifact)
 $m=Join-Path $artifact 'manifest.json';Need ((Hash $m) -ceq $manifestSha) 'Manifest pin mismatch.'
 $script:manifest=Get-Content -LiteralPath $m -Raw|ConvertFrom-Json
 Need ($manifest.source_commit -ceq $runtimeSha -and [string]$manifest.run_id -ceq $artifactRun -and [string]$manifest.run_attempt -ceq '1' -and $manifest.files.Count -eq 369 -and $manifest.overlay_file_count -eq 358) 'Manifest identity mismatch.'
 $actual=@(Get-ChildItem -LiteralPath $artifact -File -Recurse);Need ($actual.Count -eq 370) 'Artifact inventory mismatch.'
 $seen=@{}
 foreach($entry in $manifest.files){
  Need ($entry.path -notmatch '(^/|\\|(^|/)\.\.?(/|$)|:)' -and -not $seen.ContainsKey($entry.path)) 'Unsafe manifest path.'
  $seen[$entry.path]=$true;$file=Join-Path $artifact ($entry.path.Replace('/','\'))
  Need ((Test-Path -LiteralPath $file -PathType Leaf) -and (Get-Item -LiteralPath $file).Length -eq $entry.bytes -and (Hash $file) -ceq $entry.sha256) 'Manifest entry mismatch.'
  if($entry.path.StartsWith('site-overlay/')){Need ($entry.path -notmatch '(?i)(^|/)(App_Data|Web\.config|AppSettings[^/]*\.config|keys_sa\.json|SA\.json|connectionStrings\.config|machineKey\.config|qa-functional-target\.xml)(/|$)') 'Private runtime entry.'}
 }
 $dll=Join-Path $artifact 'site-overlay\bin\itexam-v2.dll'
 Need ((Hash $dll) -ceq $dllSha -and (Get-Item -LiteralPath $dll).Length -eq 3068928) 'DLL pin mismatch.'
 Copy-Item -Path (Join-Path $artifact 'site-overlay\*') -Destination $site -Recurse
 Mark 'PASS exact artifact ZIP, manifest, 369 file hashes, 358 overlay files and runtime DLL pins; no runtime build changes.'
}
function Snapshot{
 $t=Query $client "SELECT (SELECT COUNT(*) FROM dbo.Users) AS Users,(SELECT COUNT(*) FROM dbo.UserLogins) AS Links,(SELECT COUNT(*) FROM dbo.LoginTransferRequests) AS Transfers,(SELECT COUNT(*) FROM dbo.PracticeDriveJobs) AS PracticeJobs,(SELECT COUNT(*) FROM dbo.ExamPracticeCaptureJobs) AS CaptureJobs,(SELECT COUNT(*) FROM dbo.ExamPracticeArtifacts) AS Artifacts,(SELECT COUNT(*) FROM dbo.ASPStateTempSessions) AS Sessions,CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(nvarchar(max),(SELECT SessionId,Created,Expires,LockDate,LockDateLocal,LockCookie,Timeout,Locked,Flags,CONVERT(varbinary(max),SessionItemLong) AS SessionData FROM dbo.ASPStateTempSessions ORDER BY SessionId FOR XML RAW,BINARY BASE64,TYPE))),2) AS SessionFingerprint,SecurityStamp,ActiveSessionStamp,ActiveSessionLastActivityAt,LastSeenAt,UpdatedAt FROM dbo.Users"
 Need ($t.Rows.Count -eq 1 -and [int]$t.Rows[0].Users -eq 1 -and [int]$t.Rows[0].Links -eq 0 -and [int]$t.Rows[0].Transfers -eq 0 -and [int]$t.Rows[0].PracticeJobs -eq 0 -and [int]$t.Rows[0].CaptureJobs -eq 0 -and [int]$t.Rows[0].Artifacts -eq 0) 'Unexpected unrelated fixture mutation.'
 $r=$t.Rows[0];$active=(-not ($r.ActiveSessionStamp -is [DBNull])) -and ($r.ActiveSessionStamp -ceq $r.SecurityStamp) -and -not ($r.ActiveSessionLastActivityAt -is [DBNull])
 return [pscustomobject]@{active=$active;sessions=[int]$r.Sessions;userFingerprint=(Digest ([Text.Encoding]::UTF8.GetBytes((@($r.SecurityStamp,$r.ActiveSessionStamp,$r.ActiveSessionLastActivityAt,$r.LastSeenAt,$r.UpdatedAt) -join '|'))));sessionFingerprint=(Digest ([Text.Encoding]::UTF8.GetBytes((@($r.Sessions,$r.SessionFingerprint) -join '|'))))}
}
function ReadOwnedIisState{
 $manager=[Microsoft.Web.Administration.ServerManager]::new()
 try{
  $siteObj=$manager.Sites[$pool];$poolObj=$manager.ApplicationPools[$pool]
  $siteState=if($null -eq $siteObj){'Absent'}else{$siteObj.State.ToString()}
  $poolState=if($null -eq $poolObj){'Absent'}else{$poolObj.State.ToString()}
  $limit=if($null -eq $poolObj){$null}else{[double]$poolObj.ProcessModel.ShutdownTimeLimit.TotalSeconds}
  $ids=@($manager.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}|ForEach-Object{[int]$_.ProcessId})
  return [pscustomobject]@{site=$siteState;pool=$poolState;limit=$limit;ids=$ids}
 }finally{$manager.Dispose()}
}
function ReadExactOsProcess([int]$workerId){
 $cim=Get-CimInstance Win32_Process -Filter "ProcessId=$workerId" -ErrorAction Stop
 if($null -eq $cim){return $null}
 try{$proc=Get-Process -Id $workerId -ErrorAction Stop}catch{
  if($null -eq (Get-CimInstance Win32_Process -Filter "ProcessId=$workerId" -ErrorAction Stop)){return $null}
  throw
 }
 return [pscustomobject]@{proc=$proc;cim=$cim;ticks=$proc.StartTime.ToUniversalTime().Ticks}
}
function TrackOwnedWorkers($state){
 foreach($workerId in @($state.ids)){
  try{
   NeedCode ($workerId -gt 0) 'OWNED-WORKER-ID'
   $os=ReadExactOsProcess $workerId
   if($null -eq $os){continue} # exited between fresh IIS enumeration and OS read
   NeedCode ($os.proc.ProcessName -ieq 'w3wp' -and $script:webSidValue) 'OWNED-WORKER-NAME'
   $owner=Invoke-CimMethod -InputObject $os.cim -MethodName GetOwnerSid
   NeedCode ($owner.ReturnValue -eq 0 -and $owner.Sid -ceq $script:webSidValue) 'OWNED-WORKER-SID'
   $script:ownedWorkers["$($workerId):$($os.ticks)"]=[pscustomobject]@{id=$workerId;ticks=$os.ticks}
  }catch{$script:workerIdentityUncertain=$true;throw}
 }
}
function AllTrackedWorkersExited{
 if($script:workerIdentityUncertain){return $false}
 foreach($entry in $script:ownedWorkers.Values){
  $os=ReadExactOsProcess $entry.id
  if($null -eq $os){continue}
  # PID reuse is not our worker. Never kill a process based on an unverified PID.
  if($os.ticks -eq $entry.ticks){return $false}
 }
 return $true
}
function CheckOwnedState([bool]$track=$true){
 $state=ReadOwnedIisState
 if($track){TrackOwnedWorkers $state}
 $exited=AllTrackedWorkersExited
 return [pscustomobject]@{site=$state.site;pool=$state.pool;workers=@($state.ids).Count;tracked=$script:ownedWorkers.Count;exited=$exited}
}
function ChildStage([string]$name){
 VerifyNetworkIsolation
 $child.StandardInput.WriteLine((@{stage=$name}|ConvertTo-Json -Compress));$child.StandardInput.Flush()
 $read=$child.StandardOutput.ReadLineAsync()
 Need ($read.Wait(85000) -and $read.Result) 'HTTP stage timed out or child exited.'
 $result=$read.Result|ConvertFrom-Json
 Need ($result.stage -ceq $name) 'Unexpected probe protocol.'
 if(-not $result.ok){
  $case=[string]$result.case;$errorType=[string]$result.errorType
  if($case -notmatch '^[a-z0-9-]{1,64}$'){$case='suppressed'}
  if($errorType -notmatch '^[A-Za-z0-9]{1,64}$'){$errorType='suppressed'}
  $status=if($null -ne $result.status){[int]$result.status}else{0}
  Mark "STOP HTTP phase=$name case=$case status=$status errorType=$errorType."
  try{$workerState=CheckOwnedState;Mark "owned-worker check after stopped phase=$name count=$($workerState.workers) tracked=$($workerState.tracked)."}catch{Mark "owned-worker check errorType=$($_.Exception.GetType().Name)"}
  throw 'HTTP proof failed; details suppressed.'
 }
 Need ([int]$result.count -ge 0 -and [int]$result.count -le 40) 'Unexpected probe count.'
 Mark "PASS HTTP phase=$name checks=$($result.count)."
 $workerState=CheckOwnedState
 Mark "PASS owned-worker check phase=$name count=$($workerState.workers) tracked=$($workerState.tracked)."
}
function StartProbe($pem,$certPin,$username){
 $psi=[Diagnostics.ProcessStartInfo]::new();$psi.FileName=$script:python
 $psi.Arguments='-B "'+(Join-Path $repo 'tools\qa_functional_http_probe.py')+'"'
 $psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;$psi.RedirectStandardInput=$true;$psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 $p=[Diagnostics.Process]::new();$p.StartInfo=$psi;$initialized=$false
 try{
  NeedCode ($p.Start()) 'PROBE-START'
  Mark 'PASS probe process started.'
  $p.StandardInput.WriteLine((@{key=$accessKey;username=$username;password=$fixturePassword;pem=$pem;certsha=$certPin}|ConvertTo-Json -Compress));$p.StandardInput.Flush()
  $read=$p.StandardOutput.ReadLineAsync()
  NeedCode ($read.Wait(10000)) 'PROBE-INIT-TIMEOUT'
  NeedCode (-not [string]::IsNullOrEmpty($read.Result)) 'PROBE-INIT-EOF'
  try{$r=$read.Result|ConvertFrom-Json}catch{NeedCode $false 'PROBE-INIT-JSON'}
  NeedCode ($r.stage -ceq 'initialize') 'PROBE-INIT-STAGE'
  if(-not $r.ok){
   $case=[string]$r.case;$errorType=[string]$r.errorType
   if($case -notmatch '^[a-z0-9-]{1,64}$'){$case='suppressed'}
   if($errorType -notmatch '^[A-Za-z0-9]{1,64}$'){$errorType='suppressed'}
   Mark "STOP probe initialization case=$case errorType=$errorType."
   NeedCode $false 'PROBE-INIT-CASE'
  }
  $initialized=$true
  Mark 'PASS probe initialization, BOM-tolerant private stdin, certificate context.'
  return ,$p
 }finally{
  if(-not $initialized){try{if(-not $p.HasExited){$p.Kill()};$p.Dispose()}catch{}}
 }
}
function StopAndVerifyOwnedSite{
 $markerOk=$false;$stopSiteOk=$false;$stopPoolOk=$false
 try{
  [IO.File]::WriteAllBytes((Join-Path $site 'app_offline.htm'),[byte[]]@())
  $markerOk=(Get-Item -LiteralPath (Join-Path $site 'app_offline.htm')).Length -eq 0
 }catch{Mark "cleanup marker errorType=$($_.Exception.GetType().Name)"}
 Mark "cleanup markerZero=$markerOk"
 if(-not $createdSite -and -not $createdPool){
  Mark 'cleanup no site or pool was created.'
  return $markerOk
 }
 if(-not $script:mwaReady){Mark 'cleanup MWA unavailable, worker containment unknown.';return $false}
 try{$initial=CheckOwnedState;Mark "cleanup initial site=$($initial.site) pool=$($initial.pool) MWA_workers=$($initial.workers) tracked=$($initial.tracked)"}catch{Mark "cleanup initial MWA errorType=$($_.Exception.GetType().Name)"}
 if($createdSite){try{if((Get-Website -Name $pool).State -ne 'Stopped'){Stop-WebSite -Name $pool -ErrorAction Stop|Out-Null};$stopSiteOk=$true}catch{Mark "cleanup site-stop errorType=$($_.Exception.GetType().Name)"}}else{$stopSiteOk=$true}
 if($createdPool){try{if((Get-WebAppPoolState -Name $pool).Value -ne 'Stopped'){Stop-WebAppPool -Name $pool -ErrorAction Stop|Out-Null};$stopPoolOk=$true}catch{Mark "cleanup pool-stop errorType=$($_.Exception.GetType().Name)"}}else{$stopPoolOk=$true}
 Mark "cleanup stopSiteRequest=$stopSiteOk stopPoolRequest=$stopPoolOk"
 $limit=if($null -ne $script:shutdownLimit -and $script:shutdownLimit -gt 0 -and $script:shutdownLimit -le 110){[int][Math]::Ceiling($script:shutdownLimit)}else{90}
 $deadline=[DateTime]::UtcNow.AddSeconds($limit);$last=$null;$quiet=$false
 do{
  try{
   $last=CheckOwnedState
   if($last.site -cin @('Stopped','Absent') -and $last.pool -cin @('Stopped','Absent') -and $last.workers -eq 0 -and $last.exited){$quiet=$true;break}
  }catch{Mark "cleanup MWA poll errorType=$($_.Exception.GetType().Name)"}
  Start-Sleep -Milliseconds 500
 }while([DateTime]::UtcNow -lt $deadline)
 if($last){Mark "cleanup before deletion site=$($last.site) pool=$($last.pool) MWA_workers=$($last.workers) tracked=$($last.tracked) trackedExited=$($last.exited) identityUncertain=$script:workerIdentityUncertain quiet=$quiet"}
 else{Mark 'cleanup before deletion MWA state unknown.'}
 # Exact owned resource removal prevents new worker admission; still verify no owned worker afterward.
 try{if($createdSite -and (Test-Path "IIS:\Sites\$pool")){Remove-Website -Name $pool -ErrorAction Stop|Out-Null}}catch{Mark "cleanup site removal errorType=$($_.Exception.GetType().Name)"}
 try{if($createdPool -and (Test-Path "IIS:\AppPools\$pool")){Remove-WebAppPool -Name $pool -ErrorAction Stop|Out-Null}}catch{Mark "cleanup pool removal errorType=$($_.Exception.GetType().Name)"}
 $deadline=[DateTime]::UtcNow.AddSeconds(10);$last=$null;$quiet=$false
 do{
  try{
   $last=CheckOwnedState
   if($last.site -ceq 'Absent' -and $last.pool -ceq 'Absent' -and $last.workers -eq 0 -and $last.exited){$quiet=$true;break}
  }catch{Mark "cleanup after deletion MWA errorType=$($_.Exception.GetType().Name)"}
  Start-Sleep -Milliseconds 500
 }while([DateTime]::UtcNow -lt $deadline)
 if($last){Mark "cleanup after deletion site=$($last.site) pool=$($last.pool) MWA_workers=$($last.workers) tracked=$($last.tracked) trackedExited=$($last.exited) identityUncertain=$script:workerIdentityUncertain quiet=$quiet"}
 else{Mark 'cleanup after deletion MWA state unknown.'}
 return ($markerOk -and $quiet)
}

try{
 Set-Location $repo;Add-Type -AssemblyName System.Data
 Need ((Get-PSDrive -Name C).Free -ge 8GB) 'Insufficient disposable disk.'
 foreach($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH','GOOGLE_APPLICATION_CREDENTIALS','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){[Environment]::SetEnvironmentVariable($key,$null,'Process')}
 $stage='download and verify exact green overlay';FetchArtifact
 $stage='generate 42 migration schema only from exact DLL'
 $localdb=Get-Command SqlLocalDB.exe -ErrorAction SilentlyContinue
 $ld=if($localdb){$localdb.Source}else{(Get-ChildItem "$env:ProgramFiles\Microsoft SQL Server" -Filter SqlLocalDB.exe -Recurse -ErrorAction SilentlyContinue|Sort-Object FullName -Descending|Select-Object -First 1).FullName}
 Need (Test-Path -LiteralPath $ld) 'LocalDB tool not found.'
 Native $ld @('create','ITExam_CI');Native $ld @('start','ITExam_CI')
 $local=[System.Data.SqlClient.SqlConnection]::new('Data Source=(localdb)\ITExam_CI;Initial Catalog=master;Integrated Security=True;Pooling=False;Connect Timeout=10')
 try{$local.Open();$t=Query $local "SELECT CONVERT(int,SERVERPROPERTY('IsLocalDB')) AS IsLocal";Need ([int]$t.Rows[0].IsLocal -eq 1) 'Expected private LocalDB.'}finally{$local.Dispose()}
 $env:ITEXAM_MIGRATION_TEST_SQL='Data Source=(localdb)\ITExam_CI;Initial Catalog=ITExam_Migration_FunctionalHttp;Integrated Security=True;Pooling=False;Connect Timeout=10'
 $gen=Join-Path $lab 'generator';New-Item -ItemType Directory -Path $gen|Out-Null
 Copy-Item -Path (Join-Path $site 'bin\*') -Destination $gen -Recurse
 $tempSource=Join-Path $gen 'QaMigrationScripts.fixture.cs'
 $original=Get-Content -LiteralPath (Join-Path $repo 'tools\QaMigrationScripts.cs') -Raw
 $old='refs/heads/refactor/technical-audit-phase-1'
 Need ([regex]::Matches($original,[regex]::Escape($old)).Count -eq 1) 'Unexpected generator branch guard.'
 $original.Replace($old,$expectedRef)|Set-Content -LiteralPath $tempSource -Encoding UTF8
 $genExe=Join-Path $gen 'QaMigrationScripts.exe'
 Native (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') @('/nologo','/target:exe',"/out:$genExe",'/reference:System.Data.dll',"/reference:$(Join-Path $gen 'EntityFramework.dll')",$tempSource)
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
 Need ($raw -notmatch '(?im)^\s*(USE\s+|CREATE\s+DATABASE|DROP\s+DATABASE|ALTER\s+DATABASE)|xp_cmdshell|sp_execute_external_script|OPENROWSET\s*\(|OPENQUERY\s*\(' -and $raw -notmatch '(?im)^\s*[:!]|^\s*GO\s+[0-9]+') 'Unsafe schema content.'
 Need (@(Get-Content -LiteralPath (Join-Path $generated 'migration-ids.txt')).Count -eq 42) 'Unexpected migration count.'
 Mark 'PASS generated 42 migration schema from exact runtime; generator guard changed only in private temp copy.'
 $stage='install exact SQL Express'
 Need ((Get-PSDrive -Name C).Free -ge 7GB -and -not (Get-Service -Name 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue)) 'SQL bootstrap precondition.'
 $installer=Join-Path $downloads 'SQL2022-SSEI-Expr.exe'
 Invoke-WebRequest -UseBasicParsing -Uri 'https://download.microsoft.com/download/29654887-7cde-4397-bba3-d7f087970845/SQL2022-SSEI-Expr.exe' -OutFile $installer -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ceq 'E2B8E8AAD30D8B1A1922C6C0976C806F0A2E08D04B2DE100A9D70B9F94750BB1') 'SQL installer hash mismatch.'
 Need ((Get-AuthenticodeSignature -LiteralPath $installer).Status -eq 'Valid') 'SQL installer signature unverified.'
 $installerProc=Start-Process -FilePath $installer -ArgumentList @('/IACCEPTSQLSERVERLICENSETERMS','/ENU','/ACTION=Install','/quiet') -PassThru
 Need ($installerProc.WaitForExit(900000) -and $installerProc.ExitCode -eq 0) 'SQL installation failed or timed out.'
 $service='MSSQL$SQLEXPRESS'
 Need (Get-Service -Name $service -ErrorAction SilentlyContinue) 'SQL Express not available.'
 $instance=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL').SQLEXPRESS
 Need ($instance -ceq 'MSSQL16.SQLEXPRESS') 'Unexpected instance.'
 $tcp="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer\SuperSocketNetLib\Tcp"
 Set-ItemProperty -LiteralPath $tcp -Name Enabled -Value 1;Set-ItemProperty -LiteralPath $tcp -Name ListenOnAllIps -Value 0
 $loop=@()
 foreach($ip in (Get-ChildItem -LiteralPath $tcp|Where-Object{$_.PSChildName -match '^IP[0-9]+$'})){
  $value=Get-ItemProperty -LiteralPath $ip.PSPath
  if($value.IpAddress -eq '127.0.0.1'){$loop+=@($ip);Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value 1;Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpDynamicPorts -Value '';Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpPort -Value ([string]$sqlPort)}else{Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value 0}
 }
 Need ($loop.Count -eq 1) 'SQL loopback IP not unique.'
 Restart-Service -Name $service -Force
 $master=$null;$ready=$false
 for($i=0;$i -lt 10 -and -not $ready;$i++){
  $master=Conn 'master';try{$master.Open();[void](Scope $master 'master');$ready=$true}catch{$master.Dispose();$master=$null;if($i -eq 9){throw};Start-Sleep -Seconds 3}
 }
 Need $ready 'SQL TCP health failed.'
 try{
  $listeners=@(Get-NetTCPConnection -LocalPort $sqlPort -State Listen -ErrorAction SilentlyContinue)
  Need ($listeners.Count -ge 1 -and @($listeners|Where-Object{$_.LocalAddress -ne '127.0.0.1'}).Count -eq 0) 'SQL listener not exclusively loopback.'
  $stage='single early admin bootstrap'
  $t=Query $master "SELECT CASE WHEN DB_ID(N'ITExam_FunctionalHttp_CI') IS NULL THEN 1 ELSE 0 END AS Fresh,CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) AS ServerName"
  Need ([int]$t.Rows[0].Fresh -eq 1 -and -not [string]::IsNullOrWhiteSpace($t.Rows[0].ServerName)) 'Unexpected SQL catalog or identity.'
  $script:serverName=[string]$t.Rows[0].ServerName
  Exec $master 'CREATE DATABASE [ITExam_FunctionalHttp_CI]';Exec $master 'ALTER DATABASE [ITExam_FunctionalHttp_CI] SET COMPATIBILITY_LEVEL=130'
  $master.ChangeDatabase($db);[void](Scope $master $db)
  foreach($batch in [regex]::Split($raw,'(?im)^[ \t]*GO[ \t]*(?:--[^\r\n]*)?\r?$')){if(-not [string]::IsNullOrWhiteSpace($batch)){Exec $master $batch}}
  $t=Query $master "SELECT COUNT(*) AS Migrations FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration'"
  Need ([int]$t.Rows[0].Migrations -eq 42) 'Schema migration count not 42.'
  Exec $master 'CREATE TABLE dbo.ASPStateTempSessions (SessionId nvarchar(88) NOT NULL PRIMARY KEY CLUSTERED, Created datetime NOT NULL DEFAULT GETUTCDATE(), Expires datetime NOT NULL, LockDate datetime NOT NULL, LockDateLocal datetime NOT NULL, LockCookie int NOT NULL, Timeout int NOT NULL, Locked bit NOT NULL, SessionItemLong image NULL, Flags int NOT NULL DEFAULT 0); CREATE NONCLUSTERED INDEX Index_Expires ON dbo.ASPStateTempSessions(Expires);'
  Exec $master 'CREATE TABLE dbo.QaFunctionalRunMarker (RunId uniqueidentifier PRIMARY KEY,RunNonceSha256 char(64) NOT NULL,FixtureUserId int NOT NULL,FixtureUsername nvarchar(80) NOT NULL,ExpiresUtc datetime2(0) NOT NULL,EnvironmentName nvarchar(32) NOT NULL,TargetHost nvarchar(253) NOT NULL,TargetPhysicalRoot nvarchar(1024) NOT NULL);'
  $master.ChangeDatabase('master');[void](Scope $master 'master')
  $clientPassword=Password;$webPassword=Password
  Need ($clientPassword -cne $webPassword) 'Credential separation failed.'
  CreateSqlLogin $master $script:clientLogin $clientPassword;CreateSqlLogin $master $script:webLogin $webPassword
  $sa=Query $master "SELECT name,is_disabled FROM sys.sql_logins WHERE sid=0x01"
  Need ($sa.Rows.Count -eq 1 -and $sa.Rows[0].name -ceq 'sa' -and $sa.Rows[0].is_disabled) 'sa must be disabled.'
  $master.ChangeDatabase($db)
  foreach($login in @($script:clientLogin,$script:webLogin)){Exec $master "CREATE USER [$login] FOR LOGIN [$login] WITH DEFAULT_SCHEMA=dbo; ALTER ROLE db_datareader ADD MEMBER [$login];"}
  Exec $master "GRANT INSERT,UPDATE,DELETE ON dbo.QaFunctionalRunMarker TO [$script:clientLogin]; GRANT INSERT,UPDATE,DELETE ON dbo.Users TO [$script:clientLogin]; GRANT DELETE ON dbo.ASPStateTempSessions TO [$script:clientLogin]; GRANT UPDATE ON dbo.Users TO [$script:webLogin]; GRANT INSERT,UPDATE,DELETE ON dbo.ASPStateTempSessions TO [$script:webLogin]; DENY INSERT,UPDATE,DELETE ON dbo.QaFunctionalRunMarker TO [$script:webLogin];"
  $master.ChangeDatabase('msdb')
  foreach($login in @($script:clientLogin,$script:webLogin)){Exec $master "CREATE USER [$login] FOR LOGIN [$login]; DENY CONNECT TO [$login];"}
  $master.ChangeDatabase('master')
  $t=Query $master "SELECT COUNT(*) AS OtherUserDBs FROM sys.databases WHERE database_id > 4 AND name<>N'ITExam_FunctionalHttp_CI'"
  Need ([int]$t.Rows[0].OtherUserDBs -eq 0) 'Unexpected other SQL catalog.'
  Mark 'PASS one early admin bootstrap, 42 migrations, exact session schema, private marker table, limited non-admin SQL principals; sa disabled.'
 }finally{$master.Dispose()}
 $stage='enable mixed mode and verify local SQL auth'
 $sqlRoot="HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instance\MSSQLServer"
 Need ((Get-ItemProperty -LiteralPath $sqlRoot).LoginMode -eq 1) 'Expected initial Windows-only mode.'
 Set-ItemProperty -LiteralPath $sqlRoot -Name LoginMode -Value 2
 Restart-Service -Name $service -Force
 $listeners=@();for($i=0;$i -lt 10 -and $listeners.Count -eq 0;$i++){$listeners=@(Get-NetTCPConnection -LocalPort $sqlPort -State Listen -ErrorAction SilentlyContinue);if($listeners.Count -eq 0){Start-Sleep -Seconds 2}}
 Need ($listeners.Count -ge 1 -and @($listeners|Where-Object{$_.LocalAddress -ne '127.0.0.1'}).Count -eq 0) 'SQL loopback after restart failed.'
 $client=OpenScoped $script:clientLogin $clientPassword
 $web=OpenScoped $script:webLogin $webPassword;$web.Dispose()
 Mark 'PASS SQL-auth loopback, actual independently pinned server/database/principals, read-only marker for web; no admin reconnect.'
 $stage='install IIS and stage isolated root'
 Import-Module ServerManager
 $f=Install-WindowsFeature -Name Web-Server,Web-Asp-Net45,Web-Scripting-Tools,Web-AppInit -IncludeManagementTools
 Need ($f.Success -and $f.RestartNeeded.ToString() -eq 'No') 'IIS setup unavailable or reboot needed.'
 Import-Module WebAdministration
 if(-not ('Microsoft.Web.Administration.ServerManager' -as [type])){Add-Type -Path (Join-Path $env:WINDIR 'System32\inetsrv\Microsoft.Web.Administration.dll')}
 $script:mwaReady=$true
 Need (-not (Test-Path "IIS:\AppPools\$pool") -and -not (Test-Path "IIS:\Sites\$pool") -and @(Get-NetTCPConnection -LocalPort 443 -State Listen -ErrorAction SilentlyContinue).Count -eq 0) 'Dedicated IIS TLS listener unavailable.'
 $review=Join-Path $artifact 'review-only'
 Copy-Item -LiteralPath (Join-Path $review 'Web.config.qa-functional.review-template.txt') -Destination (Join-Path $site 'Web.config')
 # Private lab-only config: schema already independently migrated; never let EF create a hidden catalog.
 $webPath=Join-Path $site 'Web.config';$webDoc=[Xml.XmlDocument]::new();$webDoc.PreserveWhitespace=$false;$webDoc.Load($webPath)
 $originalWeb=$webDoc.DocumentElement.OuterXml
 $ef=$webDoc.configuration.entityFramework
 Need ($null -ne $ef -and $null -eq $ef.SelectSingleNode('contexts')) 'Unexpected EF template contexts.'
 $contexts=$webDoc.CreateElement('contexts');$context=$webDoc.CreateElement('context')
 $context.SetAttribute('type','itexam_v2.Data.ItExamDbContext, itexam-v2')
 $context.SetAttribute('disableDatabaseInitialization','true')
 [void]$contexts.AppendChild($context);[void]$ef.PrependChild($contexts);$webDoc.Save($webPath)
 $verifyWeb=[Xml.XmlDocument]::new();$verifyWeb.PreserveWhitespace=$false;$verifyWeb.Load($webPath)
 $verifyContexts=$verifyWeb.configuration.entityFramework.SelectSingleNode('contexts')
 Need ($verifyContexts.ChildNodes.Count -eq 1 -and $verifyContexts.context.type -ceq 'itexam_v2.Data.ItExamDbContext, itexam-v2' -and $verifyContexts.context.disableDatabaseInitialization -ceq 'true' -and $verifyContexts.context.Attributes.Count -eq 2 -and $verifyContexts.context.ChildNodes.Count -eq 0) 'Exact private EF initializer override missing.'
 [void]$verifyWeb.configuration.entityFramework.RemoveChild($verifyContexts)
 Need ($verifyWeb.DocumentElement.OuterXml -ceq $originalWeb) 'Unexpected Web.config change beyond private EF context.'
 Mark 'PASS private EF initializer disabled for exact context only after 42-migration schema proof; providers/session/other config unchanged; no grant change.'
 Copy-Item -LiteralPath (Join-Path $review 'Views.Web.config.review-template.txt') -Destination (Join-Path $site 'Views\Web.config')
 New-Item -ItemType Directory -Path (Join-Path $site 'App_Data\ITExamConfig') -Force|Out-Null
 Copy-Item -LiteralPath (Join-Path $review 'App_Data.config.xml.review-template.txt') -Destination (Join-Path $site 'App_Data\config.xml')
 [IO.File]::WriteAllBytes((Join-Path $site 'app_offline.htm'),[byte[]]@())
 'synthetic static cache canary -- must not be served'|Set-Content -LiteralPath (Join-Path $site 'qa-http-canary.txt') -Encoding ASCII
 $cert=New-SelfSignedCertificate -DnsName $hostName -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddHours(1)
 $cer=Join-Path $lab 'fixture.cer';Export-Certificate -Cert $cert -FilePath $cer|Out-Null
 $certPin=Hash $cer;$pem=Join-Path $lab 'fixture.pem'
 ("-----BEGIN CERTIFICATE-----"+[Environment]::NewLine+[Convert]::ToBase64String([IO.File]::ReadAllBytes($cer),[Base64FormattingOptions]::InsertLineBreaks)+[Environment]::NewLine+"-----END CERTIFICATE-----")|Set-Content -LiteralPath $pem -Encoding ASCII
 New-WebAppPool -Name $pool|Out-Null;$createdPool=$true
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedRuntimeVersion -Value 'v4.0'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedPipelineMode -Value 'Integrated'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.identityType -Value 'ApplicationPoolIdentity'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.maxProcesses -Value 1
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $false
 Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'OnDemand'
 if((Get-WebAppPoolState -Name $pool).Value -eq 'Started'){Stop-WebAppPool -Name $pool}
 $identity="IIS APPPOOL\$pool"
 Native 'icacls.exe' @($site,'/grant',($identity+':(OI)(CI)RX'),'/T','/Q')|Out-Null
 $private=Join-Path $site 'App_Data\ITExamConfig'
 $acl=Get-Acl -LiteralPath $private;$acl.SetAccessRuleProtection($true,$false)
 foreach($rule in @($acl.Access)){$acl.RemoveAccessRuleAll($rule)}
 $current=[Security.Principal.WindowsIdentity]::GetCurrent().User
 $allowed=@($current,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
 $webSid=([Security.Principal.NTAccount]::new($identity)).Translate([Security.Principal.SecurityIdentifier]);$script:webSidValue=$webSid.Value
 foreach($sid in $allowed){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
 $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($webSid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
 Set-Acl -LiteralPath $private -AclObject $acl
 $allowedIds=@($allowed|ForEach-Object{$_.Value})+@($webSid.Value)
 $verifiedAcl=Get-Acl -LiteralPath $private;Need $verifiedAcl.AreAccessRulesProtected 'Private ACL not protected.'
 foreach($rule in $verifiedAcl.Access){Need ($rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -cin $allowedIds) 'Unexpected private directory identity.'}
 $cs=BuildConnection $script:webLogin $webPassword
 $doc=New-Object Xml.XmlDocument;$root=$doc.CreateElement('connectionStrings');[void]$doc.AppendChild($root)
 [void]$root.AppendChild($doc.CreateElement('clear'));$add=$doc.CreateElement('add');$add.SetAttribute('name','ItExamDbConnection');$add.SetAttribute('providerName','System.Data.SqlClient');$add.SetAttribute('connectionString',$cs);[void]$root.AppendChild($add)
 $doc.Save((Join-Path $private 'connectionStrings.config'));$cs=$null;$doc=$null;$root=$null;$add=$null
 ('<machineKey validationKey="'+(Hex (RandomBytes 64))+'" decryptionKey="'+(Hex (RandomBytes 32))+'" validation="HMACSHA256" decryption="AES"/>')|Set-Content -LiteralPath (Join-Path $private 'machineKey.config') -Encoding UTF8
 Need (@(Get-ChildItem -LiteralPath $site -Recurse -File|Where-Object{$_.Name -match '^(keys_sa|SA)\.json$'}).Count -eq 0) 'External key file forbidden.'
 Mark 'PASS dedicated stopped pool, private ACL, exact staged artifact, certificate pin; no secret reported.'
 $stage='block all external network from lab processes before IIS activation'
 $script:python=(Get-Command python.exe -ErrorAction Stop).Source
 BlockExternal 'FunctionalFixture-IIS' (Join-Path $env:WINDIR 'System32\inetsrv\w3wp.exe')
 $sqlpid=(Get-CimInstance Win32_Service|Where-Object{$_.Name -ceq $service}).ProcessId
 BlockExternal 'FunctionalFixture-SQL' (Get-Process -Id $sqlpid).Path
 BlockExternal 'FunctionalFixture-Python' $script:python
 BlockExternal 'FunctionalFixture-Controller' (Get-Process -Id $PID).Path
 VerifyNetworkIsolation
 $check=OpenScoped $script:webLogin $webPassword;$check.Dispose()
 Mark 'PASS active non-loopback firewall restrictions for IIS, SQL, probe, controller; scoped SQL post-block.'
 $stage='create exclusively synthetic account and short-lived independent marker'
 [void][Reflection.Assembly]::LoadFrom((Join-Path $site 'bin\itexam-v2.dll'))
 $username='qa_auth_'+[Guid]::NewGuid().ToString('N');$fixturePassword=Password
 $hash=[itexam_v2.Helpers.Security.PasswordHasherHelper]::HashPassword($fixturePassword)
 $stamp=[Guid]::NewGuid().ToString('N')
 $fixtureId=[int](ParamExec $client 'INSERT INTO dbo.Users (Username,PasswordHash,FullName,Email,Role,SecurityStamp,IsActive,CreatedAt,GoogleLinkPromptHandled) OUTPUT INSERTED.Id VALUES (@name,@hash,N''Synthetic fixture'',@mail,3,@stamp,1,GETDATE(),0)' @{'@name'=$username;'@hash'=$hash;'@mail'=($username+'@example.invalid');'@stamp'=$stamp} -Scalar)
 Need ($fixtureId -gt 0) 'Synthetic fixture creation failed.';$hash=$null;$stamp=$null
 $initial=Snapshot;Need (-not $initial.active -and $initial.sessions -eq 0) 'Expected fresh fixture.'
 $keyBytes=RandomBytes 32;$accessKey=[Convert]::ToBase64String($keyBytes).TrimEnd('=').Replace('+','-').Replace('/','_');$keyDigest=Digest $keyBytes;[Array]::Clear($keyBytes,0,$keyBytes.Length)
 $nonce=Digest (RandomBytes 32);$runId=[Guid]::NewGuid()
 $now=[DateTime]::UtcNow;$issued=[DateTime]::new(($now.Ticks - ($now.Ticks % [TimeSpan]::TicksPerSecond)),[DateTimeKind]::Utc);$expires=$issued.AddMinutes(5)
 $fmt="yyyy-MM-dd'T'HH:mm:ss'Z'"
 ParamExec $client "INSERT INTO dbo.QaFunctionalRunMarker (RunId,RunNonceSha256,FixtureUserId,FixtureUsername,ExpiresUtc,EnvironmentName,TargetHost,TargetPhysicalRoot) VALUES (@run,@nonce,@id,@name,@expiry,'isolated-qa',@host,@path)" @{'@run'=$runId;'@nonce'=$nonce;'@id'=$fixtureId;'@name'=$username;'@expiry'=$expires;'@host'=$hostName;'@path'=$site}
 $markerCreated=$true
 [xml]$app=Get-Content -LiteralPath (Join-Path $review 'AppSettings.config.qa-functional.review-template.txt') -Raw
 $settings=@{'QA:FunctionalKeySha256'=$keyDigest;'QA:FunctionalUsername'=$username;'QA:FunctionalUserId'=[string]$fixtureId;'QA:FunctionalIssuedUtc'=$issued.ToString($fmt,[Globalization.CultureInfo]::InvariantCulture);'QA:FunctionalExpiresUtc'=$expires.ToString($fmt,[Globalization.CultureInfo]::InvariantCulture)}
 foreach($entry in $settings.GetEnumerator()){$node=$app.SelectSingleNode("/appSettings/add[@key='$($entry.Key)']");Need ($null -ne $node) 'Template setting absent.';$node.SetAttribute('value',$entry.Value)}
 $app.Save((Join-Path $site 'AppSettings.config'))
 [xml]$target=Get-Content -LiteralPath (Join-Path $review 'qa-functional-target.xml.review-template.txt') -Raw
 foreach($entry in (@{host=$hostName;physicalRoot=$site;dataSource=$addr;catalog=$db;login=$script:webLogin;databaseUser=$script:webLogin;originalLogin=$script:webLogin;serverName=$script:serverName;runId=$runId.ToString('D');nonceSha256=$nonce}).GetEnumerator()){$target.DocumentElement.SetAttribute($entry.Key,[string]$entry.Value)}
 $target.Save((Join-Path $private 'qa-functional-target.xml'))
 foreach($file in (Get-ChildItem -LiteralPath $private -File)){foreach($rule in (Get-Acl -LiteralPath $file.FullName).Access){Need ($rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -cin $allowedIds) 'Unexpected private file ACL.'}}
 & (Join-Path $review 'Test-QAConfig.ps1') -SiteRoot $site -FunctionalQa
 Mark 'PASS private target, fresh synthetic fixture, independent marker and reviewed config checker.'
 $stage='create exact isolated HTTPS site, still offline'
 Need ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped') 'Expected stopped app pool.'
 New-Website -Name $pool -PhysicalPath $site -ApplicationPool $pool -IPAddress 127.0.0.1 -Port 443 -HostHeader $hostName -Ssl|Out-Null;$createdSite=$true
 (Get-WebBinding -Name $pool -Protocol https).AddSslCertificate($cert.Thumbprint,'my')
 $bindings=@(Get-WebBinding -Name $pool);Need ($bindings.Count -eq 1 -and $bindings[0].protocol -ceq 'https' -and $bindings[0].bindingInformation -ceq "127.0.0.1:443:$hostName") 'Unexpected HTTPS binding.'
 # Explicitly disable IIS request log for this private site; no custom headers or body diagnostics.
 $logFilter="system.applicationHost/sites/site[@name='$pool']/logFile"
 Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $logFilter -Name enabled -Value $false
 Need (-not (Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $logFilter -Name enabled).Value) 'Private IIS logging still enabled.'
 VerifyNetworkIsolation
 $preState=ReadOwnedIisState
 NeedCode ($preState.pool -ceq 'Stopped' -and @($preState.ids).Count -eq 0 -and $null -ne $preState.limit -and $preState.limit -gt 0 -and $preState.limit -le 110) 'OWNED-POOL-SHUTDOWN-LIMIT'
 $script:shutdownLimit=$preState.limit
 Mark "PASS owned pool stopped, zero workers, read-only shutdown limit seconds=$($script:shutdownLimit)."
 $stage='start independent offline watchdog and activate only this fixture'
 $watchPath=Join-Path $lab 'watchdog.ps1'
 $watchReady=Join-Path $lab 'watchdog.ready'
 NeedCode (-not (Test-Path -LiteralPath $watchReady)) 'WATCHDOG-READY-STALE'
 @"
[IO.File]::WriteAllText('$($watchReady.Replace("'","''"))','ready')
Start-Sleep -Seconds 220
try{[IO.File]::WriteAllBytes('$($site.Replace("'","''"))\app_offline.htm',[byte[]]@())}catch{}
try{Import-Module WebAdministration;Stop-WebSite -Name '$pool' -ErrorAction Stop;Stop-WebAppPool -Name '$pool' -ErrorAction Stop}catch{}
"@|Set-Content -LiteralPath $watchPath -Encoding UTF8
 $watchdog=Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList @('-NoProfile','-NonInteractive','-File',('"' + $watchPath + '"')) -PassThru
 NeedCode (-not $watchdog.HasExited) 'WATCHDOG-START'
 $watchReadySeen=$false
 for($i=0;$i -lt 100 -and -not $watchdog.HasExited;$i++){
  try{
   if((Test-Path -LiteralPath $watchReady -PathType Leaf) -and [IO.File]::ReadAllText($watchReady) -ceq 'ready'){$watchReadySeen=$true;break}
  }catch{}
  Start-Sleep -Milliseconds 50
 }
 NeedCode ($watchReadySeen -and -not $watchdog.HasExited) 'WATCHDOG-READY'
 Mark 'PASS independent watchdog ready marker and live process.'
 $child=StartProbe $pem $certPin $username
 NeedCode ((Test-Path -LiteralPath $watchReady -PathType Leaf) -and -not $watchdog.HasExited -and [IO.File]::ReadAllText($watchReady) -ceq 'ready') 'WATCHDOG-ALIVE-AFTER-PROBE'
 Mark 'PASS watchdog remains alive before offline marker removal.'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $true
 Remove-Item -LiteralPath (Join-Path $site 'app_offline.htm') -Force
 if((Get-WebAppPoolState -Name $pool).Value -ne 'Started'){Start-WebAppPool -Name $pool}
 if((Get-Website -Name $pool).State -ne 'Started'){Start-WebSite -Name $pool}
 $activeStart=Get-Date
 $stage='pre-session route and cache denial';ChildStage 'negative'
 $after=Snapshot;Need ($after.userFingerprint -ceq $initial.userFingerprint -and $after.sessionFingerprint -ceq $initial.sessionFingerprint) 'Pre-session rejected requests mutated SQL.'
 $stage='true raw TLS original-target denial';ChildStage 'native-targets'
 $after=Snapshot;Need ($after.userFingerprint -ceq $initial.userFingerprint -and $after.sessionFingerprint -ceq $initial.sessionFingerprint) 'Raw-target rejected requests mutated SQL.'
 $stage='login view';ChildStage 'login-page'
 foreach($case in @('login-missing-csrf','login-wrong-csrf','login-wrong-csrf-cookie')){
  $stage=$case;$before=Snapshot;ChildStage $case;$after=Snapshot
  Need (-not $after.active -and $after.userFingerprint -ceq $before.userFingerprint -and $after.sessionFingerprint -ceq $before.sessionFingerprint) 'Rejected login CSRF mutated fixture/session.'
  Mark "PASS SQL unchanged phase=$case sessions=$($after.sessions)."
 }
 foreach($case in @('wrong-user','wrong-password')){
  $stage=$case;$before=Snapshot;ChildStage $case;$after=Snapshot
  Need (-not $after.active -and $after.userFingerprint -ceq $before.userFingerprint) 'Rejected login changed fixture state.'
  Mark "PASS fixture unchanged phase=$case sessionsBefore=$($before.sessions) sessionsAfter=$($after.sessions) sessionDigestUnchanged=$($before.sessionFingerprint -ceq $after.sessionFingerprint)."
 }
 $stage='actual login and authenticated proof';ChildStage 'signin'
 $active=Snapshot;Need ($active.active -and $active.sessions -ge 1) 'Expected real SQL session and active fixture stamp.'
 $owned=CheckOwnedState
 Need ($owned.workers -eq 1 -and $owned.tracked -ge 1) 'Unexpected owned worker process count.'
 Mark 'PASS actual SQL-backed session, active fixture stamp, exact app pool worker.'
 $stage='protected route denied before SQL acquisition';ChildStage 'presession-deny'
 $after=Snapshot;Need ($after.userFingerprint -ceq $active.userFingerprint -and $after.sessionFingerprint -ceq $active.sessionFingerprint) 'Pre-session denial mutated active fixture/session.'
 $stage='Forms cookie alone denied';ChildStage 'auth-only'
 $after=Snapshot;Need ($after.userFingerprint -ceq $active.userFingerprint) 'Forms-only denial touched fixture.'
 foreach($case in @('logout-wrong-csrf','logout-wrong-csrf-cookie','logout-token-without-forms')){
  $stage=$case;$before=Snapshot;ChildStage $case;$after=Snapshot
  Need ($after.active -and $after.userFingerprint -ceq $before.userFingerprint -and $after.sessionFingerprint -ceq $before.sessionFingerprint) 'Rejected logout mutated fixture/session.'
  Mark "PASS SQL unchanged phase=$case sessions=$($after.sessions)."
 }
 $stage='logout-token-without-session';$before=Snapshot;ChildStage 'logout-token-without-session';$after=Snapshot
 Need ($after.active -and $after.userFingerprint -ceq $before.userFingerprint) 'Logout without session mutated fixture.'
 Mark "PASS fixture unchanged phase=$stage sessionsBefore=$($before.sessions) sessionsAfter=$($after.sessions) sessionDigestUnchanged=$($before.sessionFingerprint -ceq $after.sessionFingerprint)."
 $stage='real local logout and old cookie denial';ChildStage 'logout'
 $after=Snapshot;Need (-not $after.active) 'Logout did not clear fixture active stamp.'
 Mark 'PASS logout cleared active stamp; old cookie denied; zero transfer/external rows.'
 $stage='wrong and expired independently provisioned marker'
 ParamExec $client 'UPDATE dbo.QaFunctionalRunMarker SET RunNonceSha256=@bad WHERE RunId=@run' @{'@bad'=(Digest (RandomBytes 32));'@run'=$runId}
 ChildStage 'wrong-marker'
 ParamExec $client 'UPDATE dbo.QaFunctionalRunMarker SET RunNonceSha256=@nonce,ExpiresUtc=@past WHERE RunId=@run' @{'@nonce'=$nonce;'@past'=$issued.AddSeconds(-1);'@run'=$runId}
 ChildStage 'expired-marker'
 $final=Snapshot;Need ($final.userFingerprint -ceq $after.userFingerprint -and $final.sessionFingerprint -ceq $after.sessionFingerprint) 'Marker rejection mutated SQL.'
 ChildStage 'stop'
 Mark 'PASS local HTTPS functional QA positive/negative proof; no hosting, external integrations, real accounts or load.'
}catch{
 $kind=$_.Exception.GetType().Name;$line=$_.InvocationInfo.ScriptLineNumber;$inner=$_.Exception.InnerException;$innerType=if($inner){$inner.GetType().Name}else{'None'}
 Mark "STOP stage=$stage line=$line errorType=$kind innerType=$innerType. No further probes."
 if($activeStart){
  try{
   $events=@(Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=$activeStart;ProviderName='ASP.NET 4.0.30319.0'} -MaxEvents 12 -ErrorAction Stop)
   foreach($event in $events){
    $message=$event.Message
    if($message -and $message.Contains($site) -and $message -match '(?im)^\s*Exception type:\s*([A-Za-z][A-Za-z0-9_.]{1,100})\s*$'){
     Mark "Correlated local ASP.NET event id=$($event.Id) exceptionType=$($Matches[1]); details suppressed."
    }
   }
  }catch{}
 }
 throw 'Disposable HTTP lab stopped; sensitive exception details suppressed.'
}finally{
 [Environment]::SetEnvironmentVariable('LAB_ARTIFACT_TOKEN',$null,'Process')
 $cleanupOk=$true;$admissionStopped=$false
 if($child){try{if(-not $child.HasExited){$child.Kill();[void]$child.WaitForExit(5000)};$child.Dispose()}catch{Mark "cleanup child errorType=$($_.Exception.GetType().Name)";$cleanupOk=$false}}
 try{$admissionStopped=StopAndVerifyOwnedSite}catch{Mark "cleanup owned site proof errorType=$($_.Exception.GetType().Name)"}
 Mark "cleanup admissionStoppedAndOwnedWorkersExited=$admissionStopped"
 if(-not $admissionStopped){$cleanupOk=$false}
 if($watchdog -and $admissionStopped){
  try{
   if(-not $watchdog.HasExited){$watchdog.Kill();[void]$watchdog.WaitForExit(5000)}
   NeedCode $watchdog.HasExited 'WATCHDOG-TEARDOWN'
   $watchdog.Dispose()
   if($watchReady -and (Test-Path -LiteralPath $watchReady)){Remove-Item -LiteralPath $watchReady -Force}
   NeedCode (-not $watchReady -or -not (Test-Path -LiteralPath $watchReady)) 'WATCHDOG-READY-CLEANUP'
   Mark 'cleanup watchdogExited=True readyMarkerAbsent=True'
  }catch{$cleanupOk=$false;Mark "cleanup watchdog errorType=$($_.Exception.GetType().Name)"}
 }
 if($client){
  try{
   if($admissionStopped -and $fixtureId -gt 0){
    [void](Scope $client $db)
    $beforeCleanup=Snapshot
    if($markerCreated){ParamExec $client 'DELETE FROM dbo.QaFunctionalRunMarker WHERE RunId=@run AND FixtureUserId=@id' @{'@run'=$runId;'@id'=$fixtureId}}
    ParamExec $client 'DELETE FROM dbo.Users WHERE Id=@id AND Username=@name' @{'@id'=$fixtureId;'@name'=$username}
    Exec $client 'DELETE FROM dbo.ASPStateTempSessions;'
    $t=Query $client "SELECT (SELECT COUNT(*) FROM dbo.Users) AS Users,(SELECT COUNT(*) FROM dbo.QaFunctionalRunMarker) AS Markers,(SELECT COUNT(*) FROM dbo.ASPStateTempSessions) AS Sessions,(SELECT COUNT(*) FROM dbo.LoginTransferRequests) AS Transfers"
    Need ([int]$t.Rows[0].Users -eq 0 -and [int]$t.Rows[0].Markers -eq 0 -and [int]$t.Rows[0].Sessions -eq 0 -and [int]$t.Rows[0].Transfers -eq 0) 'Scoped fixture cleanup incomplete.'
    Mark 'cleanup SQL rows verified: users=0, markers=0, sessions=0, transfers=0.'
   }elseif($fixtureId -gt 0){Mark 'cleanup SQL rows not verified; owned-worker containment unproven.';$cleanupOk=$false}
   else{Mark 'cleanup synthetic fixture not created.'}
  }catch{$cleanupOk=$false;Mark "cleanup SQL errorType=$($_.Exception.GetType().Name)"}finally{$client.Dispose()}
 }elseif($fixtureId -gt 0){$cleanupOk=$false;Mark 'cleanup SQL rows not verified; no scoped client.'}
 if($cert){
  try{Remove-Item -LiteralPath ("Cert:\LocalMachine\My\"+$cert.Thumbprint) -Force;Need (-not (Test-Path -LiteralPath ("Cert:\LocalMachine\My\"+$cert.Thumbprint))) 'Local lab TLS cert not removed.';Mark 'cleanup certAbsent=True'}
  catch{$cleanupOk=$false;Mark "cleanup cert errorType=$($_.Exception.GetType().Name)"}
 }
 if($service){
  try{Stop-Service -Name $service -Force -ErrorAction Stop;Need ((Get-Service -Name $service).Status -eq 'Stopped') 'SQL service not stopped.';Mark 'cleanup SQLserviceStopped=True'}
  catch{$cleanupOk=$false;Mark "cleanup SQL stop errorType=$($_.Exception.GetType().Name)"}
 }
 $privateAbsent=$true
 foreach($secretFile in @((Join-Path $site 'AppSettings.config'),(Join-Path $site 'App_Data\ITExamConfig\connectionStrings.config'),(Join-Path $site 'App_Data\ITExamConfig\machineKey.config'),(Join-Path $site 'App_Data\ITExamConfig\qa-functional-target.xml'))){
  if(Test-Path -LiteralPath $secretFile){try{Remove-Item -LiteralPath $secretFile -Force -ErrorAction Stop}catch{$privateAbsent=$false}}
  if(Test-Path -LiteralPath $secretFile){$privateAbsent=$false}
 }
 Mark "cleanup privateFilesAbsent=$privateAbsent"
 if(-not $privateAbsent){$cleanupOk=$false}
 if($cleanupOk){
  foreach($name in @($script:guardedPrograms.Keys)){try{Remove-NetFirewallRule -Name $name -ErrorAction Stop}catch{$cleanupOk=$false}}
  Mark "cleanup firewallReleaseComplete=$cleanupOk"
 }else{Mark 'cleanup egress rules retained for hosted-runner containment.'}
 foreach($p in @($site,$artifact,(Join-Path $lab 'generator'),(Join-Path $lab 'generated'),$downloads)){if(Test-Path -LiteralPath $p){try{Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction Stop}catch{}}}
 $webPassword=$null;$clientPassword=$null;$fixturePassword=$null;$accessKey=$null;$nonce=$null
 if($cleanupOk){Mark 'PASS cleanup for created scoped resources; see per-step flags; disposable hosted VM final containment.'}
 else{Mark 'FAIL cleanup verification; hosted VM destruction is final containment.';throw 'Disposable lab cleanup verification failed.'}
}
