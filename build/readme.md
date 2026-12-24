# Build packages on Windows

From the repository root, build and test before packing. Use PowerShell with the .NET 10 and 11 SDKs and Docker running.

```powershell
Set-Location build
.\do_build.ps1
.\do_test.ps1
.\do_package.ps1
```

Run `.\do_push_local.ps1` only when you want to publish to your configured local feed.
See the [Bash scripts](../build-sh/readme.md) for Linux and macOS.
