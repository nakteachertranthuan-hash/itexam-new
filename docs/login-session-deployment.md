# Deploy SQL-backed login sessions

1. Use IIS integrated mode. Release publishing applies the SQL session configuration; a plain build does not transform `Web.config`. For a manual deployment, merge the following blocks into the corresponding sections of the hosted `Web.config` without duplicating existing sections or entries. Keep the deployed `ItExamDbConnection` and the other settings. Publish `itexam-v2.dll` together with `Microsoft.AspNet.SessionState.SessionStateModule.dll` and `Microsoft.AspNet.SessionState.SqlSessionStateProviderAsync.dll`.
2. The provider uses a regular, persistent SQL table named `ASPStateTempSessions` in the existing application database. No EF migration or `aspnet_regsql` is needed. On first initialization its SQL login needs permission to create the table and its index in the login's default schema. If the runtime user cannot create objects, have the DBA provision the provider's table and index in that schema first. In steady state the runtime user needs to see the table and read, insert, update and delete its rows.
3. Before starting the app, generate keys independently for each environment using PowerShell on a trusted machine. Copy the generated element into the deployed `system.web` (one `machineKey` element only). Keep the same keys through redeploys and across IIS workers serving that site. Store the keys privately; do not commit, log, or share them with another app/environment.

```xml
<!-- Inside system.web -->
<sessionState mode="Custom" customProvider="SqlSessionStateProviderAsync" timeout="60"
              cookieless="UseCookies" regenerateExpiredSessionId="true">
  <providers>
    <add name="SqlSessionStateProviderAsync" connectionStringName="ItExamDbConnection" UseInMemoryTable="false"
         type="Microsoft.AspNet.SessionState.SqlSessionStateProviderAsync, Microsoft.AspNet.SessionState.SqlSessionStateProviderAsync" />
  </providers>
</sessionState>

<!-- Inside system.webServer/modules -->
<remove name="Session" />
<add name="Session" type="Microsoft.AspNet.SessionState.SessionStateModuleAsync, Microsoft.AspNet.SessionState.SessionStateModule"
     preCondition="integratedMode" />
```

Generate the `machineKey` element:

```powershell
function New-HexKey([int]$size) {
    $bytes = New-Object byte[] $size
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    [BitConverter]::ToString($bytes).Replace('-', '')
}
'<machineKey validationKey="{0}" decryptionKey="{1}" validation="HMACSHA256" decryption="AES" />' -f (New-HexKey 64), (New-HexKey 32)
```

The default idle windows are 60 minutes for teachers, 30 for students and 20 for other roles. To change them, merge the relevant entries into the deployed `AppSettings.config`. Set `sessionState timeout` to at least the longest configured idle window (60 by default).

```xml
<add key="LoginSession:TeacherIdleMinutes" value="60" />
<add key="LoginSession:StudentIdleMinutes" value="30" />
<add key="LoginSession:DefaultIdleMinutes" value="20" />
```

The first deployment switches away from existing in-memory sessions and may invalidate old cookies and open forms. Schedule it outside exam hours. An old device lease can still be active; use the existing transfer/recovery flow or wait for idle expiry rather than bypassing the guard. On staging, sign in, recycle IIS and verify the same browser still has its session while a second browser is sent through explicit transfer. Also verify sign-out, teacher/student idle cutoffs, and a live exam before rolling out.
