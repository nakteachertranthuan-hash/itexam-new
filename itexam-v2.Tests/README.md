# Regression tests

For Tom Select DOM regressions (Node.js 18+), run `npm install` and
`npm run test:selects` from `itexam-v2.Tests`. These use the locally vendored
Tom Select and jQuery with jsdom; no server, credentials or database is required.

The tests run without SQL Server, credentials, or a running web app. Restore with
`nuget restore itexam-v2.sln` from the repository root (on Mono, use
`mono /path/to/nuget.exe restore itexam-v2.sln`).

On Windows, build the solution with Visual Studio/MSBuild and run
`itexam-v2.Tests\bin\Debug\itexam-v2.Tests.exe --noresult`. On Mono:

```sh
xbuild itexam-v2.sln /p:Configuration=Debug \
  /p:CscToolPath="$PWD/packages/Microsoft.CodeDom.Providers.DotNetCompilerPlatform.4.1.0/tools/Roslyn-4.1.0" \
  /p:CscToolExe=csc.exe
mono itexam-v2.Tests/bin/Debug/itexam-v2.Tests.exe --noresult
```

The suite exercises exam draw and scoring logic and admin deletion/lock
decisions. It does not verify SQL transactions or Razor rendering.

Open `WorkspaceNavigationTests.html` directly in a modern browser for the
package-free client-side navigation regression checks (desktop collapse and
persistence, collapsed dashboard flyout with hover/click/keyboard access,
focus mode, mobile drawer, keyboard focus, resize and blocked storage).
The page opts into `workspace-refined` and loads the production CSS and script in isolated frames;
it does not replace signed-in Razor/role checks against the running app.

Run `node itexam-v2.Tests/TeacherDashboardNavigationTests.js` to check dashboard
deep links, Back/Forward state, unknown-hash fallback and the accessible current
section. Run `node itexam-v2.Tests/ManagementNavigationTests.js` to check modern
and Safari 13 media listeners do not interrupt school-management initialization.
These package-free tests require a Node.js runtime but no server or database.

Serve the repository locally (for example, `python3 -m http.server --bind 127.0.0.1`)
and open `/itexam-v2.Tests/TeacherRosterFilterTests.html` for the exam and
practice status badge regression checks. The page reads the dashboard view
and uses fixture rosters without starting the app or connecting to a database.

Run `node itexam-v2.Tests/TemplateUploadFeedbackTests.js` from the repo root
to check the exam and practice editor upload warnings without a web server.
