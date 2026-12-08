[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$tag = if (
  $env:RELEASE_REF -match '^v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$'
) {
  $env:RELEASE_REF
} else {
  "v$env:RELEASE_VERSION"
}

$assets = Get-ChildItem `
  -LiteralPath 'release-output' `
  -Recurse `
  -File `
  -Include '*.exe', '*.sha256', '*.tar.gz', 'SHA256SUMS.txt', 'release-manifest.json' |
  Select-Object -ExpandProperty FullName

$downloadBase = "https://github.com/$env:GITHUB_REPOSITORY/releases/download/$tag"

$releaseManifest = Get-Content -LiteralPath 'release-output\release-manifest.json' -Raw | ConvertFrom-Json
$mihomoRelease = $releaseManifest.mihomo
$dashboardRelease = $releaseManifest.metacubexd
$mihomoVersion = $mihomoRelease.version
$mihomoSourceUri = "https://github.com/MetaCubeX/mihomo/tree/$mihomoVersion"
$mihomoSourceArchiveName = "mihomo-$mihomoVersion-source.tar.gz"
$dashboardVersion = $dashboardRelease.version
$releaseNotes = (Get-Content -LiteralPath $env:RELEASE_NOTES_PATH -Raw).Trim()
if ([string]::IsNullOrWhiteSpace($releaseNotes)) {
  throw "Versioned release notes are empty: $env:RELEASE_NOTES_PATH"
}

$fullArtifact = "ClashTray-$env:RELEASE_VERSION-win-x64-Full.exe"
$fullChecksum = [System.IO.Path]::ChangeExtension($fullArtifact, '.sha256')
$noCetArtifact = "ClashTray-$env:RELEASE_VERSION-win-x64-NoCET.exe"
$noCetChecksum = [System.IO.Path]::ChangeExtension($noCetArtifact, '.sha256')

$notesLines = @(
  '## 下载',
  '',
  '请选择适合你的 Windows x64 版本：',
  '',
  '| 版本 | 适用场景 | 下载 |',
  '| --- | --- | --- |',
  "| **Full** | 内置 Mihomo，开箱即用（推荐） | [下载 EXE]($downloadBase/$fullArtifact) · [SHA-256]($downloadBase/$fullChecksum) |",
  "| **NoCET** | 为补丁较旧的 Windows 10 22H2 提供的兼容包（关闭 CET，内置 Mihomo） | [下载 EXE]($downloadBase/$noCetArtifact) · [SHA-256]($downloadBase/$noCetChecksum) |",
  '',
  "[下载完整校验清单]($downloadBase/SHA256SUMS.txt)",
  "[下载发布清单]($downloadBase/release-manifest.json)",
  '',
  '## 本版更新',
  '',
  $releaseNotes,
  '',
  '## Third-party component',
  '',
  'The Full and NoCET installers include an unmodified official Mihomo binary.',
  "- Mihomo version: $mihomoVersion",
  '- License: GNU General Public License v3.0',
  "- Corresponding Source: $mihomoSourceUri",
  "- Source archive: [$mihomoSourceArchiveName]($downloadBase/$mihomoSourceArchiveName)",
  "- MetaCubeXD version: $dashboardVersion",
  '- MetaCubeXD license: MIT',
  "- Release manifest: [$($releaseManifest.clashTrayVersion)]($downloadBase/release-manifest.json)",
  '',
  '> 安装器适用于 Windows 10/11 x64。'
)

$releaseArgs = @(
  $tag,
  '--target',
  $env:GITHUB_SHA,
  '--title',
  "ClashTray $env:RELEASE_VERSION",
  '--notes-file',
  (Join-Path $env:RUNNER_TEMP 'clashtray-release-notes.md')
)

[IO.File]::WriteAllText(
  (Join-Path $env:RUNNER_TEMP 'clashtray-release-notes.md'),
  ($notesLines -join [Environment]::NewLine),
  [Text.UTF8Encoding]::new($false))

if ($env:RELEASE_VERSION -match '-') {
  $releaseArgs += '--prerelease'
}

$releaseArgs += $assets
$releaseArgs
