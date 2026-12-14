[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# A forced add bypasses .gitignore. Use the repository patterns without global user excludes.
$ignored = @(git -C $root ls-files --cached --ignored --exclude-per-directory=.gitignore)
if ($LASTEXITCODE) { throw 'Cannot inspect the repository index.' }
if ($ignored.Count) { throw "Tracked ignored inputs: $($ignored -join ', ')" }

& (Join-Path $PSScriptRoot 'Test-ReleaseSentryDsn.ps1')
