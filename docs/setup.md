# Windows x64 setup

Use Windows 10 22H2 or Windows 11, Visual Studio with WinUI tooling and the [.NET SDK selected by the solution](../global.json). Installer builds also require Inno Setup 7.

```powershell
dotnet restore ClashTray.sln --locked-mode
dotnet build ClashTray.sln -c Release -p:Platform=x64 --no-restore
./packaging/Test-OfficialMihomo.ps1 -Configuration Release
dotnet test ClashTray.sln -c Release -p:Platform=x64 --no-build --no-restore
```

For TUN testing, install the desktop app and service together on an isolated Windows machine. See [machine checks](test-environment.md) and [installer builds](release.md).
