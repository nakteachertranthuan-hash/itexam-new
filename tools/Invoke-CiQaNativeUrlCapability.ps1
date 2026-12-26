# Native request-target capability only: harmless synthetic IIS endpoint, no app, SQL or credentials.
$ErrorActionPreference='Stop'
$expectedRef='refs/heads/lab/qa-native-url-capability-20261226'
$parent='7e906a9f2df5a16901eb1d43546cf0ec217abf31'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY_ID -cne '1471092931' -or $env:GITHUB_REF -cne $expectedRef -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Restricted hosted capability ref only.'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if((& git -C $repo rev-parse HEAD).Trim() -cne $env:GITHUB_SHA -or (& git -C $repo rev-parse HEAD^).Trim() -cne $parent){throw 'Exact parent guard failed.'}
$changed=@(& git -C $repo diff --name-only HEAD^ HEAD|Sort-Object)
$expected=@(@('.github/workflows/itexam-qa-native-url-capability.yml','tools/Invoke-CiQaNativeUrlCapability.ps1','tools/qa_native_url_capability_probe.py')|Sort-Object)
if(($changed -join '|') -cne ($expected -join '|')){throw 'Only capability harness files allowed.'}
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'qa-native-url-capability'
if(Test-Path -LiteralPath $lab){throw 'Fresh temp directory required.'}
$site=Join-Path $lab 'site';$report=Join-Path $lab 'report'
New-Item -ItemType Directory -Path $site,$report -Force|Out-Null
$pool='QaNativeUrlCapabilityFixture';$port=18444;$hostName='qa-native-capability.invalid'
$createdPool=$false;$createdSite=$false;$child=$null;$stage='initialize';$probeOK=$false
function Mark([string]$message){
 Write-Host $message
 Add-Content -LiteralPath (Join-Path $report 'stages.txt') -Value $message -Encoding UTF8
}
function Need($ok,[string]$guard){
 if(-not $ok){Mark "STOP guard=$guard";throw 'Capability guard failed.'}
}
function RemainingWorkers{
 $out=& (Join-Path $env:WINDIR 'System32\inetsrv\appcmd.exe') list wp "/apppool.name:$pool"
 if($LASTEXITCODE -ne 0){return -1}
 return @($out|Where-Object{$_ -match '^WP "'}).Count
}
function Teardown{
 $clean=$true
 try{
  [IO.File]::WriteAllBytes((Join-Path $site 'app_offline.htm'),[byte[]]@())
  Need ((Get-Item -LiteralPath (Join-Path $site 'app_offline.htm')).Length -eq 0) 'CLEANUP-MARKER'
  Mark 'PASS offline marker zero bytes.'
 }catch{$clean=$false;Mark "FAIL cleanup marker errorType=$($_.Exception.GetType().Name)"}
 if($createdSite){try{Stop-WebSite -Name $pool -ErrorAction Stop|Out-Null}catch{Mark "WARN site stop request errorType=$($_.Exception.GetType().Name)"}}
 if($createdPool){try{Stop-WebAppPool -Name $pool -ErrorAction Stop|Out-Null}catch{Mark "WARN pool stop request errorType=$($_.Exception.GetType().Name)"}}
 $stopped=$false
 for($i=0;$i -lt 60;$i++){
  try{
   $siteStopped=(-not $createdSite) -or ((Get-Website -Name $pool).State -eq 'Stopped')
   $poolStopped=(-not $createdPool) -or ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped')
   $workers=if($createdPool){RemainingWorkers}else{0}
   if($siteStopped -and $poolStopped -and $workers -eq 0){$stopped=$true;break}
  }catch{}
  Start-Sleep -Milliseconds 500
 }
 Mark "cleanup site/pool stopped+zero workers=$stopped"
 if(-not $stopped){$clean=$false}
 if($createdSite){try{Remove-Website -Name $pool -ErrorAction Stop|Out-Null;Need (-not (Test-Path "IIS:\Sites\$pool")) 'CLEANUP-SITE';Mark 'PASS owned site removed.'}catch{$clean=$false;Mark "FAIL site removal errorType=$($_.Exception.GetType().Name)"}}
 if($createdPool){try{Remove-WebAppPool -Name $pool -ErrorAction Stop|Out-Null;Need (-not (Test-Path "IIS:\AppPools\$pool")) 'CLEANUP-POOL';Mark 'PASS owned pool removed.'}catch{$clean=$false;Mark "FAIL pool removal errorType=$($_.Exception.GetType().Name)"}}
 if(Test-Path -LiteralPath $site){try{Remove-Item -LiteralPath $site -Recurse -Force -ErrorAction Stop;Need (-not (Test-Path -LiteralPath $site)) 'CLEANUP-SITE-FILES';Mark 'PASS dummy site files removed.'}catch{$clean=$false;Mark "FAIL site files errorType=$($_.Exception.GetType().Name)"}}
 return $clean
}
try{
 $stage='enable disposable IIS ASP.NET only'
 Import-Module ServerManager
 $f=Install-WindowsFeature -Name Web-Server,Web-Asp-Net45,Web-Scripting-Tools -IncludeManagementTools
 Need ($f.Success -and $f.RestartNeeded.ToString() -eq 'No') 'IIS-FEATURE'
 Import-Module WebAdministration
 Need (-not (Test-Path "IIS:\AppPools\$pool") -and -not (Test-Path "IIS:\Sites\$pool") -and @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue).Count -eq 0) 'FRESH-OWNED-BINDING'
 $rewrite=@(Get-WebGlobalModule|Where-Object{$_.Name -match 'RewriteModule'})
 Mark "IIS RewriteModule present=$($rewrite.Count -gt 0); not installed or modified."
 $stage='create synthetic boolean-only endpoint'
 @'
<configuration>
  <system.web>
    <compilation debug="false" targetFramework="4.8"/>
    <httpRuntime targetFramework="4.8"/>
    <customErrors mode="On"/>
    <sessionState mode="Off"/>
    <trace enabled="false"/>
  </system.web>
  <system.webServer>
    <modules runAllManagedModulesForAllRequests="true"/>
    <caching enabled="false" enableKernelCache="false"/>
    <httpErrors existingResponse="PassThrough"/>
  </system.webServer>
</configuration>
'@|Set-Content -LiteralPath (Join-Path $site 'Web.config') -Encoding UTF8
 @'
<%@ Application Language="C#" %>
<script runat="server">
const string Canonical = "/Account/Login";
bool Exact(string a, string b) { return System.String.Equals(a,b,System.StringComparison.Ordinal); }
string B(bool value) { return value ? "true" : "false"; }
string Expected(string label) {
  switch(label) {
    case "canonical": case "spoof-canonical": return Canonical;
    case "encoded-lower": case "spoof-encoded": return "/Account/%4cogin";
    case "encoded-upper": return "/Account/%4Cogin";
    case "encoded-prefix": return "/%41ccount/Login";
    case "encoded-slash": return "/Account%2fLogin";
    case "encoded-double": return "/Account/%254cogin";
    case "dot": return "/Account/./Login";
    case "parent": return "/x/../Account/Login";
    case "double-slash": return "/Account//Login";
    case "lowercase": return "/account/login";
    case "trailing-slash": return "/Account/Login/";
    case "empty-query": return "/Account/Login?";
    case "query": return "/Account/Login?x=1";
    case "absolute": return "http://qa-native-capability.invalid:18444/Account/Login";
    default: return null;
  }
}
void Application_BeginRequest(object sender, System.EventArgs args) {
  string native = null, raw = null, path = null, label = null;
  bool readError = false;
  try { native = Request.ServerVariables["UNENCODED_URL"]; } catch (System.Exception) { readError = true; }
  try { raw = Request.RawUrl; path = Request.Path; } catch (System.Exception) { }
  // Diagnostic case header supplies the expected *dummy test vector only*.
  // It never participates in the gate, which uses the independent native server variable.
  try { label = Request.Headers["X-Capability-Case"]; } catch (System.Exception) { }
  string expected = Expected(label);
  bool present = !System.String.IsNullOrEmpty(native);
  bool wire = present && expected != null && Exact(native, expected);
  bool nativeCanonical = Exact(native,Canonical);
  bool rawCanonical = Exact(raw,Canonical);
  bool pathCanonical = Exact(path,Canonical);
  bool equality = present && Exact(native,raw) && Exact(raw,path);
  bool gate = !readError && nativeCanonical && rawCanonical && pathCanonical && equality &&
      Request.HttpMethod == "GET" && Request.ApplicationPath == "/";
  Response.Clear();
  Response.StatusCode = gate ? 200 : 503;
  Response.TrySkipIisCustomErrors = true;
  Response.SuppressFormsAuthenticationRedirect = true;
  Response.ContentType = "application/json";
  Response.Cache.SetNoStore();
  Response.Write("{\"nativePresent\":"+B(present)+",\"nativeReadError\":"+B(readError)+
     ",\"nativeMatchesWire\":"+B(wire)+",\"nativeCanonical\":"+B(nativeCanonical)+
     ",\"rawCanonical\":"+B(rawCanonical)+",\"pathCanonical\":"+B(pathCanonical)+
     ",\"nativeEqualsManaged\":"+B(equality)+",\"canonicalGate\":"+B(gate)+"}");
  CompleteRequest();
}
</script>
'@|Set-Content -LiteralPath (Join-Path $site 'Global.asax') -Encoding UTF8
 [IO.File]::WriteAllBytes((Join-Path $site 'app_offline.htm'),[byte[]]@())
 New-WebAppPool -Name $pool|Out-Null;$createdPool=$true
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedRuntimeVersion -Value 'v4.0'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name managedPipelineMode -Value 'Integrated'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.identityType -Value 'ApplicationPoolIdentity'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel.maxProcesses -Value 1
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $false
 Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'OnDemand'
 if((Get-WebAppPoolState -Name $pool).Value -eq 'Started'){Stop-WebAppPool -Name $pool}
 & icacls.exe $site /grant ("IIS APPPOOL\$pool"+':(OI)(CI)RX') /T /Q|Out-Null
 Need ($LASTEXITCODE -eq 0) 'SITE-ACL'
 New-Website -Name $pool -PhysicalPath $site -ApplicationPool $pool -IPAddress 127.0.0.1 -Port $port -HostHeader $hostName|Out-Null;$createdSite=$true
 $bindings=@(Get-WebBinding -Name $pool)
 Need ($bindings.Count -eq 1 -and $bindings[0].protocol -ceq 'http' -and $bindings[0].bindingInformation -ceq "127.0.0.1:$($port):$hostName") 'EXACT-LOOPBACK-BINDING'
 $logFilter="system.applicationHost/sites/site[@name='$pool']/logFile"
 Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $logFilter -Name enabled -Value $false
 Need (-not (Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $logFilter -Name enabled).Value) 'DISABLE-SITE-LOGGING'
 Mark 'PASS dummy single loopback site, dedicated pool, no session, output cache/log disabled.'
 $stage='run raw loopback diagnostics'
 Set-ItemProperty "IIS:\AppPools\$pool" -Name autoStart -Value $true
 Remove-Item -LiteralPath (Join-Path $site 'app_offline.htm') -Force
 if((Get-WebAppPoolState -Name $pool).Value -ne 'Started'){Start-WebAppPool -Name $pool}
 if((Get-Website -Name $pool).State -ne 'Started'){Start-WebSite -Name $pool}
 $python=(Get-Command python.exe -ErrorAction Stop).Source
 $psi=[Diagnostics.ProcessStartInfo]::new();$psi.FileName=$python
 $psi.Arguments='-B "'+(Join-Path $repo 'tools\qa_native_url_capability_probe.py')+'"'
 $psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;$psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 $child=[Diagnostics.Process]::new();$child.StartInfo=$psi
 Need ($child.Start()) 'PROBE-START'
 $out=$child.StandardOutput.ReadToEndAsync();$err=$child.StandardError.ReadToEndAsync()
 Need ($child.WaitForExit(150000)) 'PROBE-TIMEOUT'
 $exit=$child.ExitCode
 # Validate schema/labels before logging; never print raw request/body/headers.
 $cases=@('canonical','encoded-lower','encoded-upper','encoded-prefix','encoded-slash','encoded-double','dot','parent','double-slash','lowercase','trailing-slash','empty-query','query','absolute','spoof-encoded','spoof-canonical','scope')
 $boolFields=@('nativePresent','nativeReadError','nativeMatchesWire','nativeCanonical','rawCanonical','pathCanonical','nativeEqualsManaged','canonicalGate','nativeBlock','ok')
 $summary=$null
 foreach($line in ($out.Result -split "\r?\n")){
  if([string]::IsNullOrWhiteSpace($line)){continue}
  try{$r=$line|ConvertFrom-Json}catch{Need $false 'PROBE-JSON'}
  if($r.summary){
   Need ($r.summary -cin @('PASS','CAPABILITY_UNAVAILABLE','CAPABILITY_FAILED') -and $r.ok -is [bool]) 'PROBE-SUMMARY'
   $summary=[string]$r.summary;Mark "summary=$summary ok=$($r.ok)"
  }else{
   Need ($r.case -cin $cases -and $r.ok -is [bool]) 'PROBE-CASE'
   $safe=[ordered]@{case=[string]$r.case}
   if($null -ne $r.status){Need ([int]$r.status -ge 100 -and [int]$r.status -le 599) 'PROBE-STATUS';$safe['status']=[int]$r.status}
   foreach($field in $boolFields){if($null -ne $r.$field){Need ($r.$field -is [bool]) 'PROBE-BOOL';$safe[$field]=[bool]$r.$field}}
   if($r.errorType){Need ([string]$r.errorType -match '^[A-Za-z0-9]{1,64}$') 'PROBE-ERROR-TYPE';$safe['errorType']=[string]$r.errorType}
   Mark ($safe|ConvertTo-Json -Compress)
  }
 }
 Need ($null -ne $summary) 'PROBE-NO-SUMMARY'
 $probeOK=$summary -ceq 'PASS' -and $exit -eq 0
 if(-not $probeOK){Mark 'CAPABILITY LIMITATION: no native URL guarantee; do not activate FunctionalQa.'}
 else{Mark 'PASS actual disposable IIS native original-target capability; hosting-specific capability still required.'}
}catch{
 Mark "STOP stage=$stage errorType=$($_.Exception.GetType().Name); no raw details."
}finally{
 if($child){try{if(-not $child.HasExited){$child.Kill();[void]$child.WaitForExit(5000)};$child.Dispose()}catch{}}
 $clean=Teardown
 if(-not $clean){Mark 'FAIL cleanup verification; disposable hosted runner teardown is final containment.'}
 else{Mark 'PASS exact scoped cleanup; stage report only.'}
 if(-not $probeOK -or -not $clean){throw 'Capability not proven; no activation.'}
}
