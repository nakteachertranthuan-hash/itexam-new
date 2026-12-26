# One credential-free preflight on ephemeral hosted Windows only. No SQL connection/installer, IIS feature/pool/site, or load.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'nakteachertranthuan-hash/itexam-new' -or $env:GITHUB_REF -cne 'refs/heads/lab/itexam-ci-credential-free-preflight' -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Disposable credential-free preflight branch only.'}
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if((& git -C $root rev-parse HEAD).Trim() -cne $env:GITHUB_SHA){throw 'Checkout mismatch.'}
$repo=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-credential-free-preflight'
if(Test-Path -LiteralPath $repo){throw 'Expected fresh temp only.'}
New-Item -ItemType Directory -Path $repo|Out-Null
$script:substage='initialization'
$script:clientLogin='ITExamLabClient';$script:webLogin='ITExamLabWeb'
# Public, deliberately non-secret dummy fixture values. Never contact any SQL server.
$script:clientPassword='Qa!9'+('A'*64);$script:webPassword='Qa!9'+('B'*64)
$addr='tcp:127.0.0.1,15433';$db='ITExam_LoadTest_CI';$script:privateConfig=$null
function Need($ok,$message){if(-not $ok){throw $message}}
function Mark([string]$m){Write-Host $m}
function Native($exe,$arguments){& $exe @arguments;if($LASTEXITCODE -ne 0){throw 'Native command failed.'}}
function ReportError($record){
 $line=$record.InvocationInfo.ScriptLineNumber;$kind=$record.Exception.GetType().Name
 $inner=$record.Exception.InnerException;$innerKind=if($inner){$inner.GetType().Name}else{'None'}
 Mark "FAIL stage=$script:substage; line=$line; type=$kind; innerType=$innerKind"
}
function MakeTrial([string]$name){
 $script:site=Join-Path $repo $name
 $p=Join-Path $script:site 'App_Data\ITExamConfig'
 New-Item -ItemType Directory -Path $p -Force|Out-Null
 '<connectionStrings/>'|Set-Content -LiteralPath (Join-Path $p 'connectionStrings.config') -Encoding UTF8
}
function PythonProcess([string]$login,[string]$pw,[string[]]$values,[bool]$seed=$false){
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
 $child=$null
 try{
  $child=[System.Diagnostics.Process]::Start($psi)
  Need ($null -ne $child) 'Scoped Python process could not start.'
  $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
  if(-not $child.WaitForExit(120000)){try{$child.Kill()}catch{};throw 'Scoped Python process exceeded 120-second bound.'}
  $out=$stdout.GetAwaiter().GetResult();[void]$stderr.GetAwaiter().GetResult()
  if($child.ExitCode -ne 0){throw "Scoped SQL client process failed (exit=$($child.ExitCode)); sensitive output suppressed."}
  Need (-not $out.Contains($pw.Substring(4))) 'Unexpected credential in client output.'
  return $out.Trim()
 }finally{if($child){$child.Dispose()};$psi.EnvironmentVariables.Clear()}
}
function PrivateWebConfig([bool]$fixBuilder) {
 $path=Join-Path $site 'App_Data\ITExamConfig'
 Need (Test-Path -LiteralPath $path -PathType Container) 'Missing private config directory.'
 $identity="NT AUTHORITY\LOCAL SERVICE"
 Native 'icacls.exe' @($site,'/grant',($identity+':(OI)(CI)RX'),'/T','/Q')|Out-Null
 Native 'icacls.exe' @((Join-Path $site 'App_Data'),'/grant',($identity+':(OI)(CI)M'),'/T','/Q')|Out-Null
 # Remove inherited rights BEFORE writing any secret; only current runner, local SYSTEM/Admins and IIS pool reader.
 $script:substage='ACL: protected directory and SID construction';$acl=Get-Acl -LiteralPath $path;$acl.SetAccessRuleProtection($true,$false)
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
 Mark 'PASS exact ACL helper: protected parent/allowed SID set.'
 # Existing integrated-only file may have explicit ACL; remove it, then create a file inheriting protected parent.
 $script:privateConfig=Join-Path $path 'connectionStrings.config';Remove-Item -LiteralPath $script:privateConfig -Force
 $cs=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
 if(-not $fixBuilder){
  $script:substage='original builder: DataSource property'
  $cs.DataSource=$addr
  $script:substage='original builder: remaining property setters'
  $cs.InitialCatalog=$db;$cs.IntegratedSecurity=$false;$cs.UserID=$script:webLogin;$cs.Password=$script:webPassword
  $cs.Encrypt=$true;$cs.TrustServerCertificate=$true;$cs.MultipleActiveResultSets=$true;$cs.PersistSecurityInfo=$false;$cs.ConnectTimeout=8
 }else{
  $script:substage='corrected builder: canonical indexer keywords'
  $cs['Data Source']=$addr;$cs['Initial Catalog']=$db;$cs['Integrated Security']=$false;$cs['User ID']=$script:webLogin;$cs['Password']=$script:webPassword
  $cs['Encrypt']=$true;$cs['Trust Server Certificate']=$true;$cs['MultipleActiveResultSets']=$true;$cs['Persist Security Info']=$false;$cs['Connect Timeout']=8
 }
 $doc=New-Object Xml.XmlDocument;$root=$doc.CreateElement('connectionStrings');[void]$doc.AppendChild($root)
 [void]$root.AppendChild($doc.CreateElement('clear'));$add=$doc.CreateElement('add');$add.SetAttribute('name','ItExamDbConnection');$add.SetAttribute('providerName','System.Data.SqlClient');$add.SetAttribute('connectionString',$(if($fixBuilder){$cs.PSBase.ConnectionString}else{$cs.ConnectionString}));[void]$root.AppendChild($add)
 $script:substage='write dummy XML';$doc.Save($script:privateConfig);if($fixBuilder){$cs['Password']=''}else{$cs.Password=''};$doc=$null
 foreach($rule in (Get-Acl -LiteralPath $script:privateConfig).Access){
  $sid=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
  Need ($sid -cin $allowedIds) 'Unexpected identity on private SQL configuration.'
 }
 return $webSid.Value
}

function VerifyDummyConfig([string]$webSid){
 $script:substage='verify protected directory and dummy XML roundtrip'
 $path=Split-Path $script:privateConfig -Parent
 $sidList=@([Security.Principal.WindowsIdentity]::GetCurrent().User.Value,'S-1-5-18','S-1-5-32-544',$webSid)
 $directory=Get-Acl -LiteralPath $path;Need $directory.AreAccessRulesProtected 'Directory ACL not isolated.'
 foreach($candidate in @($directory,(Get-Acl -LiteralPath $script:privateConfig))){
  $rules=@($candidate.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
  Need ($rules.Count -eq 4) 'Unexpected number of ACL identities.'
  foreach($sid in $sidList){
   $r=@($rules|Where-Object{$_.IdentityReference.Value -ceq $sid})
   Need ($r.Count -eq 1 -and $r[0].AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow) 'Missing exact allowed identity.'
   $expected=if($sid -ceq $webSid){[Security.AccessControl.FileSystemRights]::ReadAndExecute -bor [Security.AccessControl.FileSystemRights]::Synchronize}else{[Security.AccessControl.FileSystemRights]::FullControl}
   Need ($r[0].FileSystemRights -eq $expected) 'Unexpected rights for expected identity.'
  }
 }
 [xml]$document=Get-Content -LiteralPath $script:privateConfig -Raw
 $value=$document.connectionStrings.add.connectionString
 # Parsing a local dummy string only, no SqlConnection or network.
 $verify=[System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$value)
 Need ($verify['Data Source'] -ceq $addr -and $verify['Initial Catalog'] -ceq $db -and $verify['Integrated Security'] -eq $false -and $verify['User ID'] -ceq $script:webLogin -and $verify['Password'] -ceq $script:webPassword -and $verify['Encrypt'] -eq $true -and $verify['Trust Server Certificate'] -eq $true -and $verify['MultipleActiveResultSets'] -eq $true -and $verify['Persist Security Info'] -eq $false -and $verify['Connect Timeout'] -eq 8) 'Dummy connection string roundtrip mismatch.'
 Mark 'PASS all four exact ACL identities and exact rights (reader read/execute only); full dummy builder XML roundtrip.'
}
try{
 Add-Type -AssemblyName System.Data
 MakeTrial 'original';$script:substage='original helper'
 $reproduced=$false
 try{$sid=PrivateWebConfig $false;VerifyDummyConfig $sid;Mark 'ORIGINAL helper did not reproduce ArgumentException.'}
 catch{
  ReportError $_
  $argumentError=$_.Exception -is [ArgumentException] -or $_.Exception.InnerException -is [ArgumentException]
  if(-not $argumentError -or $script:substage -notlike 'original builder:*'){throw 'Original helper failed outside the predicted non-secret builder property setter.'}
  $reproduced=$true;Mark 'REPRODUCED exact ArgumentException in original builder setter; testing canonical indexer substitution.'
 }
 if($reproduced){
  MakeTrial 'corrected';$script:substage='corrected helper'
  $sid=PrivateWebConfig $true;VerifyDummyConfig $sid
  Mark 'PASS canonical indexer substitution.'
 }
 $script:substage='ProcessStartInfo dummy child environment'
 $script:python=(Get-Command python.exe -ErrorAction Stop).Source
 $probe=Join-Path $repo 'probe.py'
 @'
import os,sys
e=os.environ
login=e.get("ITEXAM_CI_SQL_LOGIN")
assert login in ("ITExamLabClient","ITExamLabWeb")
assert e.get("ITEXAM_CI_SQL_PASSWORD")=="Qa!9"+("A" if login=="ITExamLabClient" else "B")*64
assert e.get("ITEXAM_CI_SQL_AUTH")=="1"
assert e.get("GITHUB_ACTIONS")=="true" and e.get("RUNNER_ENVIRONMENT")=="github-hosted"
assert e.get("RUNNER_OS")=="Windows" and e.get("GITHUB_REPOSITORY")=="nakteachertranthuan-hash/itexam-new"
assert e.get("GITHUB_REF")=="refs/heads/lab/itexam-ci-credential-free-preflight" and e.get("GITHUB_EVENT_NAME")=="push"
assert e.get("PYTHONDONTWRITEBYTECODE")=="1"
assert not any(k in e for k in ("GITHUB_ENV","GITHUB_TOKEN","ACTIONS_RUNTIME_TOKEN","GOOGLE_APPLICATION_CREDENTIALS","K6_CLOUD_TOKEN","HTTP_PROXY","HTTPS_PROXY","ALL_PROXY","ITEXAM_PREFLIGHT_FORBIDDEN"))
assert not any(e["ITEXAM_CI_SQL_PASSWORD"] in v for v in sys.argv)
assert ("LOADTEST_PASSWORD" in e)==(login=="ITExamLabClient")
print("PASS dummy child only")
'@|Set-Content -LiteralPath $probe -Encoding UTF8
 $env:LOADTEST_PASSWORD='PREFLIGHT-NOT-A-SECRET';$env:ITEXAM_PREFLIGHT_FORBIDDEN='DUMMY-DENIED'
 Need ((PythonProcess $script:clientLogin $script:clientPassword @('-B',$probe) $true) -ceq 'PASS dummy child only') 'Dummy client environment mismatch.'
 Need ((PythonProcess $script:webLogin $script:webPassword @('-B',$probe)) -ceq 'PASS dummy child only') 'Dummy web environment mismatch.'
 Mark 'PASS child environment exact scope, dummy-only values, no secret argv or inherited forbidden variables.'
 if($reproduced){Mark 'RESULT REPRODUCED_AND_FIXED: credential-free preflight only.'}else{Mark 'RESULT NOT_REPRODUCED: no full rerun justified.'}
}catch{
 ReportError $_
 throw 'Credential-free preflight stopped; no sensitive exception message emitted.'
}finally{
 [Environment]::SetEnvironmentVariable('LOADTEST_PASSWORD',$null,'Process')
 [Environment]::SetEnvironmentVariable('ITEXAM_PREFLIGHT_FORBIDDEN',$null,'Process')
 Remove-Item -LiteralPath $repo -Recurse -Force -ErrorAction SilentlyContinue
}
