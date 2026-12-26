# Credential-free disposable preflight only. No SQL, IIS, site, network, or real credentials.
$ErrorActionPreference='Stop'
$expectedRef='refs/heads/lab/functional-qa-preflight-20261226'
$runtimeParent='7e906a9f2df5a16901eb1d43546cf0ec217abf31'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:LAB_RUNNER_ENV -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY_ID -cne '1471092931' -or $env:GITHUB_REF -cne $expectedRef -or $env:GITHUB_EVENT_NAME -cne 'push'){throw 'Exact hosted preflight ref required.'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if((& git -C $repo rev-parse HEAD).Trim() -cne $env:GITHUB_SHA -or (& git -C $repo rev-parse HEAD^).Trim() -cne $runtimeParent){throw 'Parent guard failed.'}
$changed=@(& git -C $repo diff --name-only HEAD^ HEAD|Sort-Object)
$expected=@(@('.github/workflows/itexam-functional-preflight.yml','tools/Invoke-CiFunctionalQaPreflight.ps1','tools/qa_functional_preflight_probe.py')|Sort-Object)
if(($changed -join '|') -cne ($expected -join '|')){throw 'Only preflight files allowed.'}
$lab=Join-Path (Resolve-Path $env:RUNNER_TEMP).Path 'itexam-functional-preflight'
if(Test-Path -LiteralPath $lab){throw 'Fresh temp directory required.'}
$tmp=Join-Path $lab 'tmp';$report=Join-Path $lab 'report'
New-Item -ItemType Directory -Path $tmp,$report -Force|Out-Null
$script:children=@()
function Mark([string]$message){
 Write-Host $message
 Add-Content -LiteralPath (Join-Path $report 'stages.txt') -Value $message -Encoding UTF8
}
function NeedCode($ok,[string]$code){
 if(-not $ok){Mark "STOP guard=$code";throw 'Credential-free preflight guard failed.'}
}
function ValidateLabel($value){
 $s=[string]$value
 if($s -match '^[A-Za-z0-9-]{1,80}$'){return $s}
 return 'none'
}
function Watch([bool]$fixed){
 $mode=if($fixed){'fixed'}else{'original'}
 $wd=Join-Path $tmp ("watchdog-$mode.ps1")
 $ready=Join-Path $tmp ("watchdog-$mode.ready")
 $done=Join-Path $tmp ("watchdog-$mode.done")
 $out=Join-Path $tmp ("watchdog-$mode.out")
 $err=Join-Path $tmp ("watchdog-$mode.err")
 # Harmless watchdog only. Same process startup, no site/pool commands.
 if($fixed){
 @"
[IO.File]::WriteAllText('$($ready.Replace("'","''"))','ready')
Start-Sleep -Seconds 3
[IO.File]::WriteAllText('$($done.Replace("'","''"))','done')
"@|Set-Content -LiteralPath $wd -Encoding UTF8
 }else{
 @"
Start-Sleep -Seconds 3
[IO.File]::WriteAllText('$($done.Replace("'","''"))','done')
"@|Set-Content -LiteralPath $wd -Encoding UTF8
 }
 $args=@('-NoProfile','-NonInteractive')
 if($fixed){$args+=@('-ExecutionPolicy','Bypass')}
 $args+=@('-File',('"' + $wd + '"'))
 $proc=$null;$started=$false;$readySeen=$false;$aliveAfterReady=$false;$complete=$false;$exit=-1;$policyError=$false
 try{
  $proc=Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $args -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
  $script:children+=@($proc);$started=-not $proc.HasExited
  if($fixed){
   for($i=0;$i -lt 60 -and -not $proc.HasExited;$i++){
    if(Test-Path -LiteralPath $ready -PathType Leaf){$readySeen=$true;$aliveAfterReady=-not $proc.HasExited;break}
    Start-Sleep -Milliseconds 50
   }
  }
  if($proc.WaitForExit(8000)){$exit=$proc.ExitCode;$complete=(Test-Path -LiteralPath $done -PathType Leaf)}
  else{try{$proc.Kill()}catch{}}
  if(Test-Path -LiteralPath $err){
   # No raw stderr or command output. Only classify known execution-policy text.
   $errText=Get-Content -LiteralPath $err -Raw -ErrorAction SilentlyContinue
   $policyError=([string]$errText -match 'PSSecurityException|running scripts is disabled|UnauthorizedAccess')
  }
 }catch{
  Mark "watchdog mode=$mode result=error errorType=$($_.Exception.GetType().Name)"
 }
 $ok=$started -and $exit -eq 0 -and $complete
 if($fixed){$ok=$ok -and $readySeen -and $aliveAfterReady}
 Mark "watchdog mode=$mode started=$started ready=$readySeen aliveAfterReady=$aliveAfterReady complete=$complete exit=$exit policyError=$policyError ok=$ok"
 return [pscustomobject]@{ok=$ok;policyError=$policyError;exit=$exit}
}
function Probe([string]$mode,[bool]$fixed,[bool]$forceBom=$false){
 $psi=[Diagnostics.ProcessStartInfo]::new();$psi.FileName=$script:python
 $psi.Arguments='-B "'+(Join-Path $repo 'tools\qa_functional_preflight_probe.py')+'" '+$mode
 $psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;$psi.RedirectStandardInput=$true;$psi.RedirectStandardOutput=$true;$psi.RedirectStandardError=$true
 $encodingProperty=$psi.GetType().GetProperty('StandardInputEncoding')
 $explicitNoBom=$false
 if($fixed -and $encodingProperty){
  $encodingProperty.SetValue($psi,[Text.UTF8Encoding]::new($false),$null);$explicitNoBom=$true
 }
 $child=[Diagnostics.Process]::new();$child.StartInfo=$psi;$script:children+=@($child)
 $case='none';$errorType='none';$bom='unknown';$preamble=-1;$encoding='unknown';$ok=$false
 try{
  if(-not $child.Start()){$case='PROBE-START-FAILED'}
  else{
   $encoding=ValidateLabel $child.StandardInput.Encoding.WebName
   $preamble=$child.StandardInput.Encoding.GetPreamble().Length
   $json=@{key=('A'*43);username=('qa_auth_'+('a'*32));password='dummy-fixture-not-secret';pem=$script:pem;certsha=$script:certSha}|ConvertTo-Json -Compress
   if($forceBom -or ($fixed -and -not $explicitNoBom)){
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes($json+[Environment]::NewLine)
    if($forceBom -and ($explicitNoBom -or $preamble -eq 0)){$bytes=[byte[]](@(0xEF,0xBB,0xBF)+$bytes)}
    $child.StandardInput.BaseStream.Write($bytes,0,$bytes.Length);$child.StandardInput.BaseStream.Flush()
   }else{
    # Original mechanics exactly: default StreamWriter and WriteLine/Flush.
    $child.StandardInput.WriteLine($json);$child.StandardInput.Flush()
   }
   $read=$child.StandardOutput.ReadLineAsync()
   if(-not $read.Wait(10000)){$case='PROBE-INIT-TIMEOUT'}
   elseif([string]::IsNullOrEmpty($read.Result)){$case='PROBE-INIT-EOF'}
   else{
    try{
     $r=$read.Result|ConvertFrom-Json
     if($r.stage -cne 'initialize'){$case='PROBE-INIT-STAGE'}
     else{
      $ok=[bool]$r.ok;$case=ValidateLabel $r.case;$errorType=ValidateLabel $r.errorType
      if($null -ne $r.bom){$bom=[string][bool]$r.bom}
     }
    }catch{$case='PROBE-INIT-JSON';$errorType=$_.Exception.GetType().Name}
   }
   if(-not $child.WaitForExit(5000)){try{$child.Kill()}catch{}}
  }
 }catch{$case='PROBE-PROCESS-ERROR';$errorType=$_.Exception.GetType().Name}
 Mark "probe mode=$mode explicitNoBom=$explicitNoBom forcedBom=$forceBom encoding=$encoding preambleBytes=$preamble bom=$bom ok=$ok case=$case errorType=$errorType"
 return [pscustomobject]@{ok=$ok;case=$case;errorType=$errorType;bom=$bom;preamble=$preamble;explicitNoBom=$explicitNoBom}
}
try{
 $script:python=(Get-Command python.exe -ErrorAction Stop).Source
 $version=(& $script:python --version 2>&1|Out-String).Trim()
 NeedCode ($version -match '^Python [0-9]+\.[0-9]+\.[0-9]+$') 'PYTHON-VERSION-UNEXPECTED'
 Mark "PowerShell $($PSVersionTable.PSVersion.Major).$($PSVersionTable.PSVersion.Minor); $version; hosted Windows."
 # Public root certificate only, no private key, no generated credential, no network.
 $public=@(Get-ChildItem Cert:\LocalMachine\Root|Where-Object{-not $_.HasPrivateKey -and $_.Subject -eq $_.Issuer -and $_.NotAfter -gt (Get-Date)}|Sort-Object Thumbprint|Select-Object -First 1)
 NeedCode ($public.Count -eq 1) 'PUBLIC-CA-NOT-AVAILABLE'
 $der=Join-Path $tmp 'public-ca.cer';Export-Certificate -Cert $public[0] -FilePath $der|Out-Null
 $script:certSha=(Get-FileHash -LiteralPath $der -Algorithm SHA256).Hash.ToLowerInvariant()
 $script:pem=Join-Path $tmp 'public-ca.pem'
 ("-----BEGIN CERTIFICATE-----"+[Environment]::NewLine+[Convert]::ToBase64String([IO.File]::ReadAllBytes($der),[Base64FormattingOptions]::InsertLineBreaks)+[Environment]::NewLine+"-----END CERTIFICATE-----")|Set-Content -LiteralPath $script:pem -Encoding ASCII
 Mark 'PASS public certificate PEM only; no private key or network.'
 $originalWd=Watch $false
 $fixedWd=Watch $true
 $originalProbe=Probe 'original' $false
 $inspect=Probe 'inspect' $false
 $fixedProbe=Probe 'fixed' $true
 $forced=Probe 'fixed' $true $true
 NeedCode ($fixedWd.ok -and $fixedProbe.ok -and $forced.ok) 'FIXED-PREFLIGHT-FAILED'
 if(-not $originalWd.ok -and $fixedWd.ok){
  Mark "RESULT watchdog-original-fails-fixed-passes policyError=$($originalWd.policyError)"
 }else{Mark 'RESULT watchdog-original-and-fixed-pass; prior watchdog failure not reproduced.'}
 if(-not $originalProbe.ok -and $fixedProbe.ok){
  $bomFlag=($inspect.bom -eq 'True')
  Mark "RESULT process-init-original-fails-fixed-passes originalCase=$($originalProbe.case) originalErrorType=$($originalProbe.errorType) inspectedBom=$bomFlag"
 }else{Mark 'RESULT process-init-original-and-fixed-pass; prior init failure not reproduced.'}
 Mark "PASS fixed harmless watchdog/ready handshake and UTF-8/utf-8-sig parser; forced-BOM probe observedBom=$($forced.bom)."
}finally{
 foreach($process in $script:children){try{if(-not $process.HasExited){$process.Kill()};$process.Dispose()}catch{}}
 if(Test-Path -LiteralPath $tmp){Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction Stop}
 NeedCode (-not (Test-Path -LiteralPath $tmp)) 'TEMP-CLEANUP-FAILED'
 Mark 'PASS exact credential-free temporary files removed; stage report only.'
}
