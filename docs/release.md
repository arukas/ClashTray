# 发布 Windows x64 安装器

默认选 Full。仅在补丁较旧的 Windows 10 22H2 无法启动 Full 时考虑 NoCET，这会减少一层硬件控制流防护。

```powershell
./packaging/Build-EXE.ps1 -Variant Full
./packaging/Build-EXE.ps1 -Variant NoCET
```

发布前完成[实机验收](test-environment.md)，在[版本记录](releases/)中写明未测场景。核对 [发布工作流](../.github/workflows/release.yml) 和版本号后再推送版本标签。预发布需取得授权。手动发布可单独选择 Telegram 通知。

如需启用可选错误上报，在仓库 Actions 变量中配置 `SENTRY_DSN` 并重新构建。
