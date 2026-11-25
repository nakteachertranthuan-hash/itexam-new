# Regression tests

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
