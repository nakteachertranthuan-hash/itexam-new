# Disposable GitHub-hosted Windows load lab. No production/hosting/Drive access.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'nakteachertranthuan-hash/itexam-new' -or $env:GITHUB_REF -cne 'refs/heads/lab/itexam-ci-login-pinned-schema' -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Disposable GitHub-hosted login diagnostic branch only.'}
if(-not [string]::IsNullOrEmpty($env:CI_SCHEMA_TOKEN)){throw 'Pinned artifact token must not be present in diagnostic step.'}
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
<add key="ITExam:CiLoginDiagnostic" value="true"/>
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
  $out=$stdout.GetAwaiter().GetResult();[void]$stderr.GetAwaiter().GetResult()
  if($child.ExitCode -ne 0){throw "Scoped SQL client process failed (exit=$($child.ExitCode)); sensitive output suppressed."}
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
  Need ($r.result -ceq 'PASS' -and $r.login -ceq $login -and $r.catalog -ceq $db -and $r.host -ceq '127.0.0.1' -and $r.auth -ceq 'SQL' -and $r.marker -ceq 'isolated-staging' -and $r.nonAdmin -eq $true -and $r.zeroExternalRows -eq $true) 'Scoped SQL proof mismatch.'
  $out|Set-Content -LiteralPath (Join-Path $report "$phase-$login-proof.json") -Encoding UTF8
  Mark "PASS $phase $login SQL login, exact catalog, loopback, marker, non-admin, zero Drive rows."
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
# The only HTTP workflow allowed here: one ordinary student's exact baseline login,
# and, only after a proven hidden-catalog initializer failure, one comparison login.
function SingleLogin([string]$label,[string]$username){
 Need ($label -cin @('baseline','comparison') -and $username -ceq 'lt_diag1_s001') 'Unexpected login diagnostic fixture.'
 VerifyNetworkIsolation
 Need (@([System.Net.Dns]::GetHostAddresses($hostName)).Count -eq 1 -and ([System.Net.Dns]::GetHostAddresses($hostName))[0].ToString() -eq '127.0.0.1') 'Login target must resolve only to loopback.'
 $handler=[System.Net.Http.HttpClientHandler]::new();$handler.AllowAutoRedirect=$false;$handler.UseProxy=$false;$handler.UseCookies=$true
 $handler.CookieContainer=[System.Net.CookieContainer]::new();$http=[System.Net.Http.HttpClient]::new($handler);$http.Timeout=[TimeSpan]::FromSeconds(30)
 $get=$null;$post=$null;$page=$null;$form=$null;$token=$null;$body=$null
 try{
  $script:detail="$label login GET"
  $get=$http.GetAsync("$base/Account/Login").GetAwaiter().GetResult()
  Need ([int]$get.StatusCode -eq 200) 'Login GET failed.'
  $body=$get.Content.ReadAsStringAsync().GetAwaiter().GetResult()
  $tokens=@([regex]::Matches($body,'(?is)<input\b[^>]*>')|Where-Object{$_.Value -match '(?i)\bname\s*=\s*["'']__RequestVerificationToken["'']'})
  Need ($tokens.Count -ge 1) 'Antiforgery input not found.'
  $match=[regex]::Match($tokens[0].Value,'(?i)\bvalue\s*=\s*["'']([^"'']+)["'']')
  Need $match.Success 'Antiforgery token missing.'
  $token=[System.Net.WebUtility]::HtmlDecode($match.Groups[1].Value);$body=$null;$tokens=$null;$match=$null
  $fields=[System.Collections.Generic.Dictionary[string,string]]::new()
  $fields['UsernameOrEmail']=$username;$fields['Password']=$env:LOADTEST_PASSWORD;$fields['ReturnUrl']='/Exam';$fields['__RequestVerificationToken']=$token
  $form=[System.Net.Http.FormUrlEncodedContent]::new($fields);$fields.Clear()
  $script:detail="$label login POST"
  $post=$http.PostAsync("$base/Account/Login",$form).GetAwaiter().GetResult()
  $status=[int]$post.StatusCode
  # Never read or report a POST response body, raw header, cookie or redirect URL.
  $redirect=($status -eq 302 -and $post.Headers.Location -ne $null -and $post.Headers.Location.OriginalString -cin @('/Exam',"$base/Exam"))
  $authenticated=$false;$examStatus=0
  if($redirect){
   $script:detail="$label authenticated exam GET"
   $page=$http.GetAsync("$base/Exam").GetAwaiter().GetResult();$examStatus=[int]$page.StatusCode
   if($examStatus -eq 200){$body=$page.Content.ReadAsStringAsync().GetAwaiter().GetResult();$authenticated=$body.Contains('global-logout-form');$body=$null}
  }
  Mark "$label HTTP login GET=200 POST=$status expectedRedirect=$redirect protectedExamGET=$examStatus authenticatedMarker=$authenticated."
  return [pscustomobject]@{Status=$status;ExpectedRedirect=$redirect;Authenticated=$authenticated;ExamStatus=$examStatus}
 }finally{
  foreach($item in @($get,$post,$page,$form)){if($item){$item.Dispose()}}
  $token=$null;$body=$null;$http.Dispose();$handler.Dispose()
 }
}
function ReadSafeLoginEvidence([string]$label){
 $path=Join-Path $site 'App_Data\itexam-ci-login-diagnostic.log'
 Need (Test-Path -LiteralPath $path -PathType Leaf) 'No opaque diagnostic evidence available.'
 $rows=@(Get-Content -LiteralPath $path)
 Need ($rows.Count -gt 0 -and $rows.Count -le 100) 'Unexpected diagnostic evidence size.'
 $phase='(create-database|database-exists|migration-history|lock-user|user-update|user-query|other)'
 $errorChain='(?:none|[A-Za-z_][A-Za-z0-9_]*(?::SqlNumber=-?[0-9]+)?(?:/[A-Za-z_][A-Za-z0-9_]*(?::SqlNumber=-?[0-9]+)?){0,5})'
 foreach($row in $rows){
  Need ($row -cmatch "^db begin phase=$phase$" -or $row -cmatch "^db end phase=$phase zero=(true|false|unknown) error=$errorChain$" -or $row -cmatch "^(mvc|aspnet) error=$errorChain$") 'Opaque diagnostic line outside approved enum.'
  Mark "$label opaque $row"
 }
 return ,$rows
}
function ReadLoginState([string]$label){
 $out=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\ci_login_state.py'))
 $state=$out|ConvertFrom-Json
 Need ($state.result -ceq 'PASS' -and $state.fixtureUsers -eq 1 -and $state.otherAttempts -eq 0 -and $state.activeSessions -in @(0,1) -and $state.persistedSessions -ge 0) 'Unexpected scoped login counts.'
 Mark "$label SQL fixtureUsers=$($state.fixtureUsers) activeSessions=$($state.activeSessions) persistedSessions=$($state.persistedSessions) attempts=$($state.otherAttempts) zero external rows."
 return $state
}

try{
 Set-Location $repo;Add-Type -AssemblyName System.Data
 $stage='upfront custom function dispatch guard';$script:detail='PS command resolution';Assert-ITExamLabFunctionResolution 'upfront';$script:detail='dispatch guard completed'
 $stage='upfront credential-free canonical builder guard';$script:detail='dummy roundtrip';VerifyDummyBuilder;$script:detail='guard completed'
 Need ((Get-PSDrive -Name C).Free -ge 8GB) 'Insufficient system drive space (8 GiB minimum).'
 foreach($key in @('ITEXAM_GOOGLE_EMAIL_SA_JSON','ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH','GOOGLE_APPLICATION_CREDENTIALS','K6_CLOUD_TOKEN','K6_CLOUD_STACK_ID','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY')){[Environment]::SetEnvironmentVariable($key,$null,'Process')}
 $stage='restore/build';Config $repo
 Native 'nuget.exe' @('restore','itexam-v2.sln','-NonInteractive')
 $vswhere=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
 $msbuild=(& $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe'|Select-Object -First 1)
 Need (Test-Path -LiteralPath $msbuild) 'MSBuild missing.'
 Native $msbuild @('itexam-v2.sln','/m','/p:Configuration=Release','/p:MvcBuildViews=true','/verbosity:minimal')
 Native 'node.exe' @('loadtest/test_staging.mjs');Native 'python.exe' @('-B','loadtest/test_reconcile.py');Native 'python.exe' @('-B','loadtest/test_ci_sql_auth.py')
 Mark 'PASS Release/Razor build and offline guard tests.'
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
 # Probe compilation needs exact build dependencies, not any executable from the artifact.
 $gen=Join-Path $lab 'probe-runtime';New-Item -ItemType Directory -Path $gen|Out-Null
 Copy-Item -Path (Join-Path $repo 'bin\*') -Destination $gen -Recurse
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
 $stage='install ODBC and full IIS (no k6)'
 $odbc=Join-Path $downloads 'msodbcsql18.msi'
 # Microsoft WinGet manifest Microsoft.msodbcsql.18 v18.7.1.1, US x64; explicit official download and SHA.
 Invoke-WebRequest -UseBasicParsing -Uri 'https://download.microsoft.com/download/d624e1c6-293b-4d6f-91b8-6e515a5d6a77/amd64/1033/msodbcsql.msi' -OutFile $odbc -TimeoutSec 120
 Need ((Get-FileHash -LiteralPath $odbc -Algorithm SHA256).Hash -ceq '21EF69E4B942F18ACED55FA7C3A8D7263004E113A96690BAC7509645E1B1A310') 'ODBC driver installer checksum mismatch.'
 Need ((Get-AuthenticodeSignature -LiteralPath $odbc).Status -eq 'Valid') 'ODBC driver signature unverified.'
 $odbcInstall=Start-Process -FilePath msiexec.exe -ArgumentList @('/i',('"'+$odbc+'"'),'/quiet','/norestart','IACCEPTMSODBCSQLLICENSETERMS=YES') -PassThru
 Need ($odbcInstall.WaitForExit(180000) -and $odbcInstall.ExitCode -eq 0) 'ODBC driver setup failed or needs restart.'
 Native 'python.exe' @('-m','pip','install','--disable-pip-version-check','--only-binary=:all:','pyodbc==5.2.0')
 Native 'python.exe' @('-c',"import pyodbc; assert 'ODBC Driver 18 for SQL Server' in pyodbc.drivers()")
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
 # Separate CI-only diagnostic assembly: no application source edits, no binary artifact upload.
 $stage='compile private opaque diagnostic probes'
 $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
 $probeExe=Join-Path $gen 'ProbeCiEfExists.exe'
 Native $csc @('/nologo','/target:exe',"/out:$probeExe",'/reference:System.Data.dll',"/reference:$(Join-Path $gen 'EntityFramework.dll')",(Join-Path $repo 'tools\Probe-CiEfExists.cs'))
 @'
<configuration><configSections><section name="entityFramework" type="System.Data.Entity.Internal.ConfigFile.EntityFrameworkSection, EntityFramework" requirePermission="false"/></configSections><entityFramework><providers><provider invariantName="System.Data.SqlClient" type="System.Data.Entity.SqlServer.SqlProviderServices, EntityFramework.SqlServer"/></providers></entityFramework></configuration>
'@|Set-Content -LiteralPath "$probeExe.config" -Encoding UTF8
 $diagDll=Join-Path $site 'bin\ITExamCiLoginDiagnostic.dll'
 Native $csc @('/nologo','/target:library',"/out:$diagDll",'/reference:System.Data.dll','/reference:System.Web.dll','/reference:System.Configuration.dll',"/reference:$(Join-Path $site 'bin\EntityFramework.dll')","/reference:$(Join-Path $site 'bin\System.Web.Mvc.dll')",(Join-Path $repo 'tools\CiLoginDiagnostic.cs'))
 Need ($web.SelectNodes('/configuration/entityFramework/contexts').Count -eq 0) 'Baseline must use unchanged default EF initializer.'
 $module=$web.CreateElement('add');$module.SetAttribute('name','ITExamCiLoginDiagnosticError');$module.SetAttribute('type','ITExamCiLoginDiagnostic.ErrorModule, ITExamCiLoginDiagnostic');[void]$web.configuration.'system.webServer'.modules.AppendChild($module)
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
 BlockExternal 'ITExamLoadLab-EfProbe' $probeExe
 BlockExternal 'ITExamLoadLab-HttpDiagnostic' (Get-Process -Id $PID).Path
 $sqlpid=(Get-CimInstance Win32_Service|Where-Object{$_.Name -ceq $service}).ProcessId
 BlockExternal 'ITExamLoadLab-SQL' (Get-Process -Id $sqlpid).Path
 BlockExternal 'ITExamLoadLab-ClientPython' $script:python
 VerifyNetworkIsolation
 Mark 'PASS non-loopback outbound firewall filters active for IIS, SQL, local Python, read-only EF probe and HTTP diagnostic client.'
 $stage='post-isolation scoped SQL authentication'
 SqlProof 'post-block'
 VerifyNetworkIsolation
 $stage='read-only EF database existence vs proven scoped marker'
 $existsOutput=@(& $probeExe $script:privateConfig)
 if($existsOutput.Count -eq 1 -and $existsOutput[0] -cmatch '^EF_EXISTS_ERROR type=[A-Za-z_][A-Za-z0-9_]*(?::SqlNumber=-?[0-9]+)?(?:/[A-Za-z_][A-Za-z0-9_]*(?::SqlNumber=-?[0-9]+)?){0,5}$'){Mark $existsOutput[0]}
 Need ($LASTEXITCODE -eq 0 -and $existsOutput.Count -eq 1 -and $existsOutput[0] -cin @('EF_EXISTS_TRUE','EF_EXISTS_FALSE')) 'Read-only EF probe failed; opaque diagnostic output withheld.'
 $efExists=$existsOutput[0];Mark "PASS exact scoped 42 migrations and marker; read-only EF probe result=$efExists."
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
 Need ($owner.ReturnValue -eq 0 -and $owner.Sid -ceq $webSid) 'IIS worker does not actually run as the verified app pool SID.'
 Mark 'PASS IIS worker process owner is the exact verified local web SID.'
 SqlProof 'post-boot'
 Mark 'PASS full IIS HTTPS login and isolated zero-Drive fixture.'
 $b=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();try{$rng.GetBytes($b)}finally{$rng.Dispose()}
 $env:LOADTEST_PASSWORD='QA!' + [Convert]::ToBase64String($b);Write-Output "::add-mask::$env:LOADTEST_PASSWORD"
 $stage='verify single-user diagnostic function dispatch';$script:detail='PS command resolution';Assert-ITExamLabFunctionResolution 'pre-diagnostic';$script:detail='dispatch guard completed'
 Add-Type -AssemblyName System.Net.Http
 $stage='seed exactly one synthetic ordinary student'
 $seed=PythonProcess $script:clientLogin $script:clientPassword @('-B',(Join-Path $repo 'loadtest\seed.py'),'--database',$db,'--port',[string]$sqlPort,'--run','diag1','--students','1') $true
 $fixture=$seed|ConvertFrom-Json
 Need ($fixture.QA_PREFIX -ceq 'lt_diag1' -and $fixture.STUDENTS -eq 1 -and $fixture.examId -gt 0) 'Unexpected fixture.'
 $baselineState=ReadLoginState 'before baseline'
 Need ($baselineState.activeSessions -eq 0) 'Fresh fixture must be unsigned in.'
 $stage='one ordinary student baseline login'
 $baseline=SingleLogin 'baseline' 'lt_diag1_s001'
 $afterBaseline=ReadLoginState 'after baseline'
 if($baseline.Status -ne 500){
  Mark 'STOP baseline did not reproduce HTTP 500; no config comparison or load.'
  Need ($baseline.ExpectedRedirect -and $baseline.Authenticated -and $afterBaseline.activeSessions -eq 1) 'Baseline login unsuccessful without 500.'
  Mark 'PASS one baseline authenticated login; original failure not reproduced.'
 }else{
  $stage='review opaque baseline evidence'
  $rows=ReadSafeLoginEvidence 'baseline'
  $hidden=($rows -contains 'db end phase=database-exists zero=true error=none')
  $create=($rows -contains 'db begin phase=create-database') -and @($rows|Where-Object{$_ -match '^db end phase=create-database zero=unknown error=.*SqlNumber='}).Count -ge 1
  Need ($efExists -ceq 'EF_EXISTS_FALSE' -and $hidden -and $create -and $afterBaseline.activeSessions -eq 0) 'HTTP 500 not proven as hidden-catalog initializer CREATE denial; comparison refused.'
  Mark 'PROVEN baseline EF hidden-catalog existence false and initializer attempted CREATE with SQL error; no active session.'
  $stage='QA-only disable initializer in disposable site after proven failure'
  VerifyNetworkIsolation;SqlProof 'before-comparison'
  Stop-WebSite -Name $pool;Stop-WebAppPool -Name $pool
  Need ((Get-WebAppPoolState -Name $pool).Value -eq 'Stopped' -and (Get-Website -Name $pool).State -eq 'Stopped') 'Own site/pool must be stopped.'
  [xml]$web=Get-Content -LiteralPath (Join-Path $site 'Web.config') -Raw
  Need ($web.SelectNodes('/configuration/entityFramework/contexts').Count -eq 0) 'Unexpected existing EF contexts.'
  $contexts=$web.CreateElement('contexts');$context=$web.CreateElement('context');$context.SetAttribute('type','itexam_v2.Data.ItExamDbContext, itexam-v2');$context.SetAttribute('disableDatabaseInitialization','true');[void]$contexts.AppendChild($context);[void]$web.configuration.entityFramework.PrependChild($contexts)
  $web.Save((Join-Path $site 'Web.config'))
  Remove-Item -LiteralPath (Join-Path $site 'App_Data\itexam-ci-login-diagnostic.log') -Force
  VerifyNetworkIsolation;Start-WebAppPool -Name $pool;Start-WebSite -Name $pool
  $stage='one ordinary student comparison login without runtime initializer'
  $comparison=SingleLogin 'comparison' 'lt_diag1_s001'
  $comparisonRows=ReadSafeLoginEvidence 'comparison'
  $afterComparison=ReadLoginState 'after comparison'
  SqlProof 'after-comparison';VerifyNetworkIsolation
  Need ($comparison.ExpectedRedirect -and $comparison.Authenticated -and $comparison.ExamStatus -eq 200 -and $afterComparison.activeSessions -eq 1 -and $afterComparison.persistedSessions -ge 1) 'QA comparison login/session did not pass.'
  Need (@($comparisonRows|Where-Object{$_ -match '^db begin phase=(database-exists|create-database)$'}).Count -eq 0) 'Runtime initializer still attempted after reviewed context setting.'
  $worker=Get-CimInstance Win32_Process -Filter "ProcessId=$(OnePid)"
  $owner=Invoke-CimMethod -InputObject $worker -MethodName GetOwnerSid
  Need ($owner.ReturnValue -eq 0 -and $owner.Sid -ceq $webSid) 'Comparison worker owner mismatch.'
  Mark 'PASS comparison authenticated ordinary student, protected Exam GET, scoped active SQL session and persisted SQL session row; no load.'
 }
 Mark 'Single-user diagnostic complete. No k6, no IIS recycle test or 30/100/150 load.'

}catch{
 $kind=$_.Exception.GetType().Name;$line=$_.InvocationInfo.ScriptLineNumber;$inner=$_.Exception.InnerException;$innerType=if($inner){$inner.GetType().Name}else{'None'}
 Mark "STOP stage=$stage; detail=$script:detail; load tiers NOT RUN. Line=$line; errorType=$kind; innerType=$innerType."
 throw 'Disposable lab stopped; sensitive exception details suppressed. See stage report.'
}finally{
 [Environment]::SetEnvironmentVariable('LOADTEST_PASSWORD',$null,'Process')
 if($script:proc){try{if(-not $script:proc.HasExited){$script:proc.Kill()};$script:proc.Dispose()}catch{}}
 if($script:createdSite){try{Stop-WebSite -Name $pool -ErrorAction Stop}catch{}}
 if($script:createdPool){try{Stop-WebAppPool -Name $pool -ErrorAction Stop}catch{}}
 if($script:privateConfig -and (Test-Path -LiteralPath $script:privateConfig)){Remove-Item -LiteralPath $script:privateConfig -Force -ErrorAction SilentlyContinue}
 if($service -and (Get-Service -Name $service -ErrorAction SilentlyContinue)){try{Stop-Service -Name $service -Force -ErrorAction Stop}catch{}}
 # Prevent accidental secret publication even in synthetic process evidence files.
 foreach($f in @(Get-ChildItem -LiteralPath $report -File)){try{$content=Get-Content -LiteralPath $f.FullName -Raw;foreach($secret in @($script:clientPassword,$script:webPassword)){if($secret -and $content -and ($content.Contains($secret) -or $content.Contains($secret.Substring(4)))){Remove-Item -LiteralPath $f.FullName -Force;break}}}catch{Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue}}
 $script:clientPassword=$null;$script:webPassword=$null
 # Only opaque allowlisted stage/proof lines. Never upload raw runtime logs, instrumentation, config, keys, DB files, or certificate.
 # Hosted VM is destroyed automatically; never touch any user or hosting machine.
}
