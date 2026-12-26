# Exact teardown-only hosted fixture. No ITExam runtime, SQL, credentials, k6 or external service.
$ErrorActionPreference='Stop'
Set-StrictMode -Version 2
function Need($ok,[string]$message){if(-not $ok){throw $message}}
function Mark([string]$message){Write-Host $message}
$ref='refs/heads/qa/technical-audit-iis-teardown-fixture'
$parent='d54a8270b93cbf448f145cc0354333aa3b3a7dab'
$sourceBlob='90ac25d8afe495975067e74d4b8180e969ddc0de'
Need ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows' -and
 $env:GITHUB_EVENT_NAME -ceq 'push' -and $env:GITHUB_RUN_ATTEMPT -ceq '1' -and $env:GITHUB_REPOSITORY -ceq 'nakteachertranthuan-hash/itexam-new' -and $env:GITHUB_REF -ceq $ref) 'Exact disposable fixture only.'
Need ((Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).Caption -match '^Microsoft Windows Server 2025\b') 'Exact Windows2025 image required.'
$head=(& git rev-parse HEAD).Trim();$actualParent=(& git rev-parse HEAD^).Trim()
Need ($LASTEXITCODE -eq 0 -and $head -ceq $env:GITHUB_SHA -and $actualParent -ceq $parent) 'Exact fixture parent mismatch.'
$delta=@(& git diff-tree --no-commit-id --name-only -r HEAD^ HEAD)
$expected=@('tools/Invoke-G1IisTeardownFixture.ps1','.github/workflows/itexam-g1-iis-teardown-fixture.yml')
Need ($LASTEXITCODE -eq 0 -and $delta.Count -eq 2 -and @($delta|Where-Object{$_ -cnotin $expected}).Count -eq 0) 'Exact fixture delta mismatch.'
& git diff --quiet HEAD --
Need ($LASTEXITCODE -eq 0) 'Tracked source modified.'
$source=Join-Path $PSScriptRoot 'Invoke-G1RouteLab.ps1'
$blob=(& git rev-parse 'HEAD:tools/Invoke-G1RouteLab.ps1').Trim()
Need ($LASTEXITCODE -eq 0 -and $blob -ceq $sourceBlob) 'Reviewed inert source mismatch.'
$si=Get-Item -LiteralPath $source -ErrorAction Stop
Need (-not $si.PSIsContainer -and -not ($si.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $si.Length -le 200000) 'Reviewed source shape refused.'
# Parse and dot-source *only* the exact no-SQL helpers. Never source or execute
# the original full-app harness or fake SQL cleanup flags.
$tokens=$null;$errors=$null
$ast=[System.Management.Automation.Language.Parser]::ParseFile($source,[ref]$tokens,[ref]$errors)
Need ($errors.Count -eq 0) 'Reviewed source parse refused.'
$helperNames=@('ReadOwnedIisState','ReadExactOsProcess','ReadVerifiedOwnedWorker','OneOwnedWorker','TrackedOwnedWorkersExited',
 'Get-ITExamG1TrackedWorkerKey','Assert-ITExamG1DrainSnapshot','Test-ITExamG1DrainComplete','Assert-ITExamG1SiteStopTransition','Remove-ITExamG1OwnedIis',
 'ExternalInterfaces','BlockExternal','VerifyNetworkIsolation','Get-ITExamG1PrivateItemOrNull','Assert-ITExamG1PrivateTree','Get-ITExamG1PrivateIoCode','Test-ITExamG1PrivateTransientCode')
foreach($name in $helperNames){
 $helper=@($ast.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name},$true))
 Need ($helper.Count -eq 1) 'Exact reviewed helper missing.'
 . ([scriptblock]::Create($helper[0].Extent.Text))
}
function ShaBytes([byte[]]$bytes){$h=[Security.Cryptography.SHA256]::Create();try{return ([BitConverter]::ToString($h.ComputeHash($bytes))).Replace('-','').ToLowerInvariant()}finally{$h.Dispose()}}
function Assert-RunnerTemp{
 $raw=[string]$env:RUNNER_TEMP
 Need ($raw -cmatch '^[A-Za-z]:\\' -and $raw -notmatch '(^|[\\/])\.\.?([\\/]|$)') 'Runner temp lexical guard.'
 $full=[IO.Path]::GetFullPath($raw).TrimEnd('\')
 $resolved=Resolve-Path -LiteralPath $raw -ErrorAction Stop
 Need ($resolved.Provider.Name -ceq 'FileSystem' -and [IO.Path]::GetFullPath($resolved.ProviderPath).TrimEnd('\') -ieq $full -and
  $raw.TrimEnd('\') -ieq $full -and $full -ine [IO.Path]::GetPathRoot($full).TrimEnd('\')) 'Runner temp resolution refused.'
 $item=Get-Item -LiteralPath $full -Force -ErrorAction Stop;$depth=0
 Need ($item.FullName -ieq $full) 'Runner temp identity refused.'
 while($null -ne $item){
  $depth++;Need ($depth -le 32 -and $item.PSIsContainer -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Runner temp ancestor refused.'
  if($null -eq $item.Parent){break};$item=Get-Item -LiteralPath $item.Parent.FullName -Force -ErrorAction Stop
 }
 return $full
}
$temp=Assert-RunnerTemp
$lab=Join-Path $temp 'itexam-g1-iis-teardown-only'
$site=Join-Path $lab 'site';$appData=Join-Path $site 'App_Data';$configDir=Join-Path $appData 'ITExamConfig'
$leaf=Join-Path $configDir 'connectionStrings.config';$certFile=Join-Path $lab 'fixture.cer';$logRoot=Join-Path $lab 'logs'
$report=Join-Path $temp 'itexam-g1-iis-teardown-fixture-report.json'
Need (-not (Test-Path -LiteralPath $lab) -and -not (Test-Path -LiteralPath $report)) 'Fixture/report must be fresh.'
$pool='ITExamLoadLab';$hostName='itexam-load.staging.example';$webPort=18443
$hosts=Join-Path $env:WINDIR 'System32\drivers\etc\hosts'
$ruleName='ITExamG1IisTeardownFixture-w3wp'
$script:guardedPrograms=@{};$script:guardedInterfaces=$null
$script:createdPool=$false;$script:createdSite=$false;$script:iisCleanupActive=$false
$script:iisCleanupStage='not-started';$script:iisCleanupDetail='none';$script:privateTreeReason='none'
$script:hostsTouched=$false;$script:hostsBefore=$null;$script:hostsAfterHash=$null
$webSid=$null;$runtimeWorker=$null;$cert=$null;$rootCreated=$false;$leafCreated=$false;$aclProof=$null
$booted=$false;$shutdown=$false;$leafGone=$false;$privateGone=$false;$firewallGone=$false;$hostsCertGone=$false
$stage='fresh-root';$failure='none';$ioCode=0
$script:isolationStage='not-started';$script:sslPortBindingState='not-checked'
function Assert-FixtureRoot{
 Need ((Assert-RunnerTemp) -ieq $temp -and [IO.Path]::GetFullPath($lab) -ieq (Join-Path $temp 'itexam-g1-iis-teardown-only')) 'Owned root path mismatch.'
 $item=Get-ITExamG1PrivateItemOrNull $lab
 Need ($rootCreated -and $null -ne $item -and $item.PSIsContainer -and $item.FullName -ieq $lab -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Owned fixture root identity unverified.'
}
function Assert-NoFixtureWorker{
 Need ($shutdown -and -not $script:createdSite -and -not $script:createdPool) 'Fixture shutdown not verified.'
 $mgr=[Microsoft.Web.Administration.ServerManager]::new()
 try{
  Need ($null -eq $mgr.Sites[$pool] -and $null -eq $mgr.ApplicationPools[$pool] -and
   @($mgr.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}).Count -eq 0) 'Owned IIS absence not verified.'
 }finally{$mgr.Dispose()}
 if($runtimeWorker){
  $tracked=@{};$tracked[(Get-ITExamG1TrackedWorkerKey $runtimeWorker)]=$runtimeWorker
  Need (TrackedOwnedWorkersExited $tracked) 'Recorded owned worker remains.'
 }
}
function Assert-ExactFixtureAcl{
 # No cleanup ACL mutation. Compare the previously captured ACLs before deletion.
 Need ($null -ne $aclProof) 'Fixture ACL proof unavailable.'
 foreach($path in @($site,$appData,$configDir,$leaf)){
  $item=Get-ITExamG1PrivateItemOrNull $path
  Need ($null -ne $item -and $item.FullName -ieq $path -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Fixture ACL path refused.'
  Need ((Get-Acl -LiteralPath $path -ErrorAction Stop).Sddl -ceq $aclProof[$path]) 'Fixture ACL changed; no deletion.'
 }
}
function Test-OwnedSslBindingAbsent{
 $candidate=@(Get-ChildItem IIS:\SslBindings -ErrorAction Stop|Where-Object{$_.Port -eq $webPort})
 return ($candidate.Count -eq 0)
}
function Remove-FixturePrivate{
 Assert-NoFixtureWorker;Assert-FixtureRoot
 # This fixture creates no SQL instance/database/principal and contains no
 # credential. No SQL-dependent helper is invoked, nor any SQL state fabricated.
 $children=@(Get-ChildItem -LiteralPath $lab -Force -ErrorAction Stop)
 Need (@($children|Where-Object{$_.Name -cnotin @('site','logs','fixture.cer')}).Count -eq 0) 'Unexpected fixture root child.'
 Assert-ITExamG1PrivateTree $lab $temp
 if($leafCreated){
  Assert-ExactFixtureAcl
  $item=Get-ITExamG1PrivateItemOrNull $leaf
  Need ($null -ne $item -and -not $item.PSIsContainer -and $item.FullName -ieq $leaf -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Exact synthetic config leaf refused.'
  Remove-Item -LiteralPath $leaf -Force -ErrorAction Stop
  Need ($null -eq (Get-ITExamG1PrivateItemOrNull $leaf)) 'Exact synthetic config leaf remains.'
  $script:leafGone=$true
 }
 # Bounded retry only on the same reviewed transient IO codes and exact path.
 for($attempt=1;$attempt -le 3;$attempt++){
  Assert-NoFixtureWorker;Assert-FixtureRoot;Assert-ITExamG1PrivateTree $lab $temp
  try{
   Remove-Item -LiteralPath $lab -Recurse -Force -ErrorAction Stop
   Need ($null -eq (Get-ITExamG1PrivateItemOrNull $lab)) 'Owned fixture tree remains.'
   return
  }catch{
   $code=Get-ITExamG1PrivateIoCode $_
   if($attempt -eq 3 -or -not (Test-ITExamG1PrivateTransientCode $code)){throw}
   Start-Sleep -Milliseconds 500
  }
 }
}
function Remove-FixtureIsolation{
 $script:isolationStage='shutdown-reproof'
 Assert-NoFixtureWorker
 $script:isolationStage='ssl-binding-absence'
 $sslAbsent=Test-OwnedSslBindingAbsent
 $script:sslPortBindingState=if($sslAbsent){'absent'}else{'present'}
 Need $sslAbsent 'Owned HTTPS binding removal not verified; retain certificate and egress.'
 if($script:hostsTouched){
  $script:isolationStage='hosts-hash'
  Need ((Get-FileHash -LiteralPath $hosts -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $script:hostsAfterHash) 'Hosts changed outside fixture edit.'
  $script:isolationStage='hosts-restore'
  [IO.File]::WriteAllBytes($hosts,$script:hostsBefore)
  $script:isolationStage='hosts-restoration-proof'
  Need ((Get-FileHash -LiteralPath $hosts -Algorithm SHA256).Hash.ToLowerInvariant() -ceq (ShaBytes $script:hostsBefore)) 'Hosts restoration not verified.'
 }
 if($cert){
  foreach($store in @('My','Root')){
   $category=if($store -ceq 'My'){'cert-my'}else{'cert-root'}
   $script:isolationStage=$category+'-lookup'
   $path='Cert:\LocalMachine\'+$store+'\'+$cert.Thumbprint
   if(Test-Path -LiteralPath $path){
    $c=Get-Item -LiteralPath $path -ErrorAction Stop
    $script:isolationStage=$category+'-identity'
    Need ($c.Thumbprint -ceq $cert.Thumbprint -and $c.Subject -ceq $cert.Subject) 'Owned certificate identity refused.'
    $script:isolationStage=$category+'-remove'
    Remove-Item -LiteralPath $path -Force -ErrorAction Stop
   }
   $script:isolationStage=$category+'-absence'
   Need (-not (Test-Path -LiteralPath $path)) 'Owned certificate remains.'
  }
 }
 $script:hostsCertGone=$true
 # Keep egress deny until worker, binding, private tree and hosts/cert proof.
 $script:isolationStage='private-tree-gate'
 Need $privateGone 'Private tree not removed; retain isolation.'
 if($script:guardedPrograms.ContainsKey($ruleName)){
  $script:isolationStage='firewall-verify'
  VerifyNetworkIsolation
  $script:isolationStage='firewall-identity'
  $found=@(Get-NetFirewallRule -Name $ruleName -ErrorAction Stop)
  Need ($found.Count -eq 1) 'Owned firewall identity ambiguous.'
  $program=[Environment]::ExpandEnvironmentVariables([string]($found[0]|Get-NetFirewallApplicationFilter).Program)
  Need ($program -ieq $script:guardedPrograms[$ruleName]) 'Owned firewall identity changed.'
  $script:isolationStage='firewall-remove'
  Remove-NetFirewallRule -Name $ruleName -ErrorAction Stop
 }
 $script:isolationStage='firewall-absence'
 Need (-not (Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue)) 'Owned firewall rule remains.'
 $script:firewallGone=$true
 $script:isolationStage='complete'
}
try{
 New-Item -ItemType Directory -Path $lab -ErrorAction Stop|Out-Null;$rootCreated=$true
 Assert-FixtureRoot
 New-Item -ItemType Directory -Path $configDir,$logRoot -Force -ErrorAction Stop|Out-Null
 Assert-ITExamG1PrivateTree $lab $temp
 $stage='iis-local-features'
 Import-Module ServerManager -ErrorAction Stop
 $feature=Install-WindowsFeature -Name Web-Server,Web-Asp-Net45,Web-Scripting-Tools -IncludeManagementTools
 Need ($feature.Success -and $feature.RestartNeeded.ToString() -eq 'No') 'Local IIS feature setup refused.'
 Import-Module WebAdministration -ErrorAction Stop
 if(-not ('Microsoft.Web.Administration.ServerManager' -as [type])){Add-Type -Path (Join-Path $env:WINDIR 'System32\inetsrv\Microsoft.Web.Administration.dll')}
 $stage='fresh-iis-identity'
 $mgr=[Microsoft.Web.Administration.ServerManager]::new()
 try{
  Need ($null -eq $mgr.Sites[$pool] -and $null -eq $mgr.ApplicationPools[$pool] -and
   @($mgr.WorkerProcesses|Where-Object{$_.AppPoolName -ceq $pool}).Count -eq 0 -and
   @($mgr.Sites|ForEach-Object{$_.Bindings}|Where-Object{$_.BindingInformation -match ':18443:'}).Count -eq 0) 'Fixture name/port already in use.'
 }finally{$mgr.Dispose()}
 Need (Test-OwnedSslBindingAbsent) 'Existing SSL binding refused.'
 Need (@(Get-NetTCPConnection -LocalPort $webPort -State Listen -ErrorAction SilentlyContinue).Count -eq 0) 'Existing TCP listener refused.'
 Need (-not (Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue)) 'Existing firewall rule refused.'
 Need ((Get-Content -LiteralPath $hosts -Raw) -notmatch [regex]::Escape($hostName)) 'Existing hostname refused.'
 New-WebAppPool -Name $pool -ErrorAction Stop|Out-Null;$script:createdPool=$true
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedRuntimeVersion -Value 'v4.0'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedPipelineMode -Value 'Integrated'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.identityType -Value 'ApplicationPoolIdentity'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.maxProcesses -Value 1
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $false
 Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'OnDemand'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name recycling.disallowOverlappingRotation -Value $true
 if((Get-WebAppPoolState -Name $pool).Value -eq 'Started'){Stop-WebAppPool -Name $pool -ErrorAction Stop}
 Need ((Get-WebAppPoolState -Name $pool).Value -ceq 'Stopped') 'Fixture pool not stopped.'
 $stage='harmless-local-app'
 $xml='<configuration><connectionStrings configSource="App_Data\ITExamConfig\connectionStrings.config" /></configuration>'
 $aspx='<%@ Page Language="C#" %><% Response.ContentType="text/plain"; Response.Cache.SetCacheability(System.Web.HttpCacheability.NoCache); Response.Write(System.Configuration.ConfigurationManager.ConnectionStrings.Count == 0 ? "ITEXAM_SYNTHETIC_IIS_OK" : "FAIL"); %>'
 [IO.File]::WriteAllText((Join-Path $site 'Web.config'),$xml,[Text.UTF8Encoding]::new($false))
 [IO.File]::WriteAllText((Join-Path $site 'fixture.aspx'),$aspx,[Text.UTF8Encoding]::new($false))
 # Reproduce the original ACL exactly as initial setup, on new owned paths only.
 $stage='initial-owned-acl'
 $identity="IIS APPPOOL\$pool"
 $null=& icacls.exe $site /grant ($identity+':(OI)(CI)RX') /T /Q 2>&1
 Need ($LASTEXITCODE -eq 0) 'Initial fixture site ACL refused.'
 $null=& icacls.exe $appData /grant ($identity+':(OI)(CI)M') /T /Q 2>&1
 Need ($LASTEXITCODE -eq 0) 'Initial fixture App_Data ACL refused.'
 $acl=Get-Acl -LiteralPath $configDir;$acl.SetAccessRuleProtection($true,$false)
 foreach($rule in @($acl.Access)){$acl.RemoveAccessRuleAll($rule)}
 $current=[Security.Principal.WindowsIdentity]::GetCurrent().User
 $allowed=@($current,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
 $poolSid=([Security.Principal.NTAccount]::new($identity)).Translate([Security.Principal.SecurityIdentifier]);$webSid=$poolSid.Value
 foreach($sid in $allowed){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
 $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($poolSid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
 Set-Acl -LiteralPath $configDir -AclObject $acl
 $dirAcl=Get-Acl -LiteralPath $configDir;$allowedIds=@($allowed|ForEach-Object{$_.Value})+@($webSid)
 Need $dirAcl.AreAccessRulesProtected 'Fixture protected directory ACL not verified.'
 $dirRules=@($dirAcl.Access)
 foreach($rule in $dirRules){Need ($rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -cin $allowedIds -and $rule.AccessControlType.ToString() -ceq 'Allow') 'Unexpected fixture ACL identity or deny.'}
 foreach($sid in @($allowedIds|Sort-Object -Unique)){
  $matches=@($dirRules|Where-Object{$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -ceq $sid})
  Need ($matches.Count -ge 1) 'Expected fixture ACL identity absent.'
  $required=if($sid -ceq $webSid){[Security.AccessControl.FileSystemRights]::ReadAndExecute -bor [Security.AccessControl.FileSystemRights]::Synchronize}else{[Security.AccessControl.FileSystemRights]::FullControl}
  foreach($r in $matches){Need ([int]$r.FileSystemRights -eq [int]$required -and -not $r.IsInherited) 'Fixture protected ACL rights differ.'}
 }
 [IO.File]::WriteAllText($leaf,'<connectionStrings><clear /></connectionStrings>',[Text.UTF8Encoding]::new($false));$leafCreated=$true
 $leafRules=@((Get-Acl -LiteralPath $leaf).Access)
 foreach($rule in $leafRules){
  $sid=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
  $required=if($sid -ceq $webSid){[Security.AccessControl.FileSystemRights]::ReadAndExecute -bor [Security.AccessControl.FileSystemRights]::Synchronize}else{[Security.AccessControl.FileSystemRights]::FullControl}
  Need ($sid -cin $allowedIds -and $rule.AccessControlType.ToString() -ceq 'Allow' -and [int]$rule.FileSystemRights -eq [int]$required -and $rule.IsInherited) 'Unexpected synthetic leaf ACL identity/rights.'
 }
 foreach($sid in @($allowedIds|Sort-Object -Unique)){Need (@($leafRules|Where-Object{$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -ceq $sid}).Count -ge 1) 'Expected synthetic leaf ACL identity absent.'}
 $aclProof=@{};foreach($path in @($site,$appData,$configDir,$leaf)){$aclProof[$path]=(Get-Acl -LiteralPath $path).Sddl}
 Assert-ExactFixtureAcl
 $stage='local-host-certificate'
 $script:hostsBefore=[IO.File]::ReadAllBytes($hosts);$script:hostsTouched=$true
 Add-Content -LiteralPath $hosts -Value @('',('127.0.0.1 '+$hostName)) -Encoding ASCII
 $script:hostsAfterHash=(Get-FileHash -LiteralPath $hosts -Algorithm SHA256).Hash.ToLowerInvariant()
 $resolved=@([Net.Dns]::GetHostAddresses($hostName))
 Need ($resolved.Count -eq 1 -and $resolved[0].ToString() -ceq '127.0.0.1') 'Fixture hostname not exclusive loopback.'
 $cert=New-SelfSignedCertificate -DnsName $hostName -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(1)
 Export-Certificate -Cert $cert -FilePath $certFile -ErrorAction Stop|Out-Null
 Import-Certificate -FilePath $certFile -CertStoreLocation Cert:\LocalMachine\Root -ErrorAction Stop|Out-Null
 $stage='egress-deny'
 Need (@(Get-NetFirewallProfile|Where-Object{-not $_.Enabled}).Count -eq 0) 'Firewall inactive.'
 BlockExternal $ruleName (Join-Path $env:WINDIR 'System32\inetsrv\w3wp.exe')
 VerifyNetworkIsolation
 $stage='owned-https-site'
 Need ((Get-WebAppPoolState -Name $pool).Value -ceq 'Stopped' -and -not (Test-Path "IIS:\Sites\$pool")) 'Pool/site boot gate refused.'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $true
 Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'AlwaysRunning'
 New-Website -Name $pool -PhysicalPath $site -ApplicationPool $pool -IPAddress 127.0.0.1 -Port $webPort -HostHeader $hostName -Ssl -ErrorAction Stop|Out-Null
 $script:createdSite=$true
 $binding=@(Get-WebBinding -Name $pool -Protocol https)
 Need ($binding.Count -eq 1 -and $binding[0].bindingInformation -ceq "127.0.0.1:$($webPort):$hostName") 'Owned HTTPS binding refused.'
 $binding[0].AddSslCertificate($cert.Thumbprint,'my')
 $mgr=[Microsoft.Web.Administration.ServerManager]::new()
 try{
  $s=$mgr.Sites[$pool];Need ($null -ne $s -and $s.Name -ceq $pool) 'Owned site missing.'
  $s.LogFile.Directory=$logRoot;$mgr.CommitChanges()
 }finally{$mgr.Dispose()}
 if((Get-WebAppPoolState -Name $pool).Value -ne 'Started'){Start-WebAppPool -Name $pool -ErrorAction Stop}
 if((Get-Website -Name $pool).State -ne 'Started'){Start-WebSite -Name $pool -ErrorAction Stop}
 VerifyNetworkIsolation
 $stage='one-local-worker'
 # Proxy disabled, ordinary certificate validation intact, exact loopback
 # hostname/binding previously proven; no redirect/retry/external request.
 $request=[Net.HttpWebRequest]::Create("https://$($hostName):$webPort/fixture.aspx")
 $request.Proxy=$null;$request.AllowAutoRedirect=$false;$request.Timeout=60000;$request.ReadWriteTimeout=10000
 $response=$request.GetResponse()
 try{
  Need ([int]$response.StatusCode -eq 200 -and $response.ContentLength -le 1024) 'Synthetic local HTTPS response refused.'
  $stream=$response.GetResponseStream();$buffer=New-Object byte[] 1025;$count=0
  try{
   while($count -lt $buffer.Length){$n=$stream.Read($buffer,$count,$buffer.Length-$count);if($n -eq 0){break};$count+=$n}
   Need ($count -lt $buffer.Length -and [Text.Encoding]::UTF8.GetString($buffer,0,$count) -ceq 'ITEXAM_SYNTHETIC_IIS_OK') 'Synthetic config access marker missing.'
  }finally{$stream.Dispose()}
 }finally{$response.Dispose()}
 $runtimeWorker=OneOwnedWorker
 Assert-ExactFixtureAcl;VerifyNetworkIsolation
 $booted=$true;Mark 'PASS fixed synthetic HTTPS marker and one exact owned worker, ACL unchanged.'
}catch{
 $failure=$stage;Mark ('STOP fixture stage='+$stage+'; details suppressed.')
}finally{
 # Without a verified worker/site/pool absence, nothing releases isolation or
 # deletes owned files. Never kill a process, modify ACL, or grant permission.
 if($script:createdPool -or $script:createdSite){
  try{Remove-ITExamG1OwnedIis;$shutdown=$true;Assert-NoFixtureWorker;Mark 'PASS exact pool-first IIS teardown.'}catch{$shutdown=$false;if($failure -ceq 'none'){$failure='iis-teardown'}}
 }elseif($rootCreated -and (Get-Module WebAdministration) -and ('Microsoft.Web.Administration.ServerManager' -as [type])){
  try{$shutdown=$true;Assert-NoFixtureWorker}catch{$shutdown=$false}
 }
 if($shutdown -and $rootCreated){
  try{Remove-FixturePrivate;$privateGone=$true;Mark 'PASS fixture private tree absent with existing ACL.'}catch{$ioCode=Get-ITExamG1PrivateIoCode $_;if($failure -ceq 'none'){$failure='private-delete'}}
 }
 if($shutdown -and $privateGone){
  try{Remove-FixtureIsolation;Mark 'PASS owned egress, hosts and certificate restoration.'}catch{Mark ('FAIL fixture isolation substage='+$script:isolationStage+' sslPortBindingState='+$script:sslPortBindingState);if($failure -ceq 'none'){$failure='isolation-restore'}}
 }
 $passed=($booted -and $shutdown -and $leafGone -and $privateGone -and $firewallGone -and $hostsCertGone -and $failure -ceq 'none')
 # Fixed enum/booleans only; report path outside private tree, never publish raw logs.
 [ordered]@{fixture='iis-teardown-only';image='windows-2025';booted=$booted;exactWorkerRemoved=$shutdown;syntheticConfigLeafRemoved=$leafGone;privateTreeRemoved=$privateGone;
  firewallRestored=$firewallGone;hostsCertificateRestored=$hostsCertGone;failureStage=$failure;boundedIisStage=$script:iisCleanupStage;boundedIisDetail=$script:iisCleanupDetail;boundedIsolationStage=$script:isolationStage;sslPortBindingState=$script:sslPortBindingState;privateIoCode=$ioCode;passed=$passed}|ConvertTo-Json -Compress|Set-Content -LiteralPath $report -Encoding UTF8
 if(-not $passed){throw 'Synthetic IIS fixture failed closed; not app/CAS/load evidence.'}
 Mark 'PASS independent synthetic IIS teardown-only fixture; no application, SQL, CAS, capacity or release inference.'
}
