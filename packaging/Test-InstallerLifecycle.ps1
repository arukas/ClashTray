[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FullInstaller,
    [Parameter(Mandatory)][string]$NoCetInstaller,
    [Parameter(Mandatory)][string]$ResultsDirectory
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Installer lifecycle tests require a disposable GitHub-hosted Windows runner.'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$serviceName = 'ClashTrayService'
$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
$programRoot = Join-Path $env:ProgramData 'ClashTray'
$userRoot = Join-Path $env:LOCALAPPDATA 'ClashTray'
$installRoot = Join-Path $env:ProgramFiles 'ClashTray RC Verification'
$serviceFile = Join-Path $installRoot 'App\ClashTray.Service.exe'
foreach ($path in @($serviceKey, $programRoot, $userRoot, $installRoot)) {
    if (Test-Path -LiteralPath $path) {
        throw "Expected a clean runner before testing the installer: $path"
    }
}

$full = (Resolve-Path -LiteralPath $FullInstaller).Path
$noCet = (Resolve-Path -LiteralPath $NoCetInstaller).Path
$results = [IO.Path]::GetFullPath($ResultsDirectory)
New-Item -ItemType Directory -Path $results | Out-Null

function Invoke-SetupProcess {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Name,
        [string[]]$Arguments = @(),
        [switch]$ExpectFailure,
        [switch]$Uninstall
    )
    $log = Join-Path $results "$Name.log"
    $options = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/LOG="{0}"' -f $log))
    $process = Start-Process -FilePath $Path -ArgumentList ($options + $Arguments) -WindowStyle Hidden -PassThru
    try {
        if (-not $process.WaitForExit(180000)) {
            $process.Kill($true)
            throw "$Name exceeded its three-minute deadline."
        }
        if (($process.ExitCode -ne 0) -ne $ExpectFailure.IsPresent) {
            Get-Content -LiteralPath $log -Tail 30 -ErrorAction SilentlyContinue | Write-Host
            throw "$Name returned unexpected exit code $($process.ExitCode)."
        }
        if ($Uninstall) {
            # Inno's original uninstaller exits so its second phase can remove it.
            # The second phase still owns the post-uninstall cleanup at that point.
            $deadline = [Diagnostics.Stopwatch]::StartNew()
            while ($true) {
                $tail = @(Get-Content -LiteralPath $log -Tail 16 -ErrorAction Stop)
                if ($tail -match 'Log closed\.$') {
                    if (!($tail -match 'Uninstallation process succeeded\.$')) {
                        throw "$Name closed the uninstall log without reporting success. See $log"
                    }
                    break
                }
                if ($deadline.Elapsed.TotalSeconds -ge 180) { throw "$Name did not finish its second phase. See $log" }
                Start-Sleep -Milliseconds 200
            }
        }
        Write-Host "$Name returned exit code $($process.ExitCode)."
    } finally {
        $process.Dispose()
    }
}

function Assert-ServiceReady {
    if ((Get-Service -Name $serviceName).Status -ne 'Running') {
        throw 'The installed Windows service is not running.'
    }
    & $serviceFile --verify-service
    if ($LASTEXITCODE -ne 0) {
        throw "The installed service failed its named-pipe check with exit code $LASTEXITCODE."
    }
}

$installArguments = @('/SP-', ('/DIR="{0}"' -f $installRoot))
Invoke-SetupProcess -Path $full -Name 'clean-full-install' -Arguments $installArguments
Assert-ServiceReady
$serviceDescription = 'ClashTray lifecycle verification'
Set-Service -Name $serviceName -Description $serviceDescription
$oldImagePath = (Get-ItemProperty -LiteralPath $serviceKey -Name ImagePath).ImagePath

$oldHashes = @{}
foreach ($path in @(
    $serviceFile,
    (Join-Path $installRoot 'App\ClashTray.App.exe'),
    (Join-Path $programRoot 'core\mihomo.exe'),
    (Join-Path $programRoot 'core\mihomo.manifest.json'),
    (Join-Path $programRoot 'geo\GeoIP.dat'),
    (Join-Path $programRoot 'ui\index.html')
)) {
    $oldHashes[$path] = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash
}
foreach ($entry in Get-ChildItem -LiteralPath $installRoot -File -Filter 'unins*.*') {
    $oldHashes[$entry.FullName] = (Get-FileHash -Algorithm SHA256 -LiteralPath $entry.FullName).Hash
}

New-Item -ItemType Directory -Path $userRoot | Out-Null
$userMarker = Join-Path $userRoot 'installer-test-user-data.txt'
Set-Content -LiteralPath $userMarker -Value 'keep'

# A stale backup must never be restored or discarded by a later setup invocation.
$staleBackup = Join-Path $installRoot 'App.previous'
New-Item -ItemType Directory -Path $staleBackup | Out-Null
$backupMarker = Join-Path $staleBackup 'previous-install.txt'
Set-Content -LiteralPath $backupMarker -Value 'previous'
Invoke-SetupProcess -Path $noCet -Name 'upgrade-with-existing-backup' -Arguments $installArguments -ExpectFailure
Assert-ServiceReady
if ((Get-Content -LiteralPath $backupMarker -Raw).Trim() -ne 'previous') {
    throw 'The installer consumed a backup it did not create.'
}
[IO.File]::Delete($backupMarker)
[IO.Directory]::Delete($staleBackup)

# Compile the production installer script with an invalid service executable.
# This exercises Inno rollback and a real SCM startup failure without a product test flag.
$fixture = Join-Path $env:RUNNER_TEMP ('clashtray-failed-upgrade-' + [guid]::NewGuid().ToString('N'))
foreach ($component in @('App', 'Core', 'Dashboard', 'Geo')) {
    New-Item -ItemType Directory -Path (Join-Path $fixture $component) | Out-Null
}
Set-Content -LiteralPath (Join-Path $fixture 'App\ClashTray.Service.exe') -Value 'not a Windows executable'
Set-Content -LiteralPath (Join-Path $fixture 'Core\mihomo.exe') -Value 'replacement core fixture'
Set-Content -LiteralPath (Join-Path $fixture 'Core\mihomo.manifest.json') -Value '{}'
Set-Content -LiteralPath (Join-Path $fixture 'Dashboard\index.html') -Value 'replacement dashboard fixture'
Set-Content -LiteralPath (Join-Path $fixture 'Geo\GeoIP.dat') -Value 'replacement geo fixture'

$iscc = Get-Command ISCC.exe -ErrorAction Stop
$productVersion = & (Join-Path $PSScriptRoot 'Get-ProductVersion.ps1')
$fixtureVersion = "$($productVersion.VersionPrefix)-installer-test"
$compilerArguments = @(
    '/Qp', "/DPackageVersion=$fixtureVersion", "/DPackageFileVersion=$($productVersion.VersionPrefix).0",
    "/DPayloadRoot=$fixture", "/DOutputDirectory=$fixture", "/DRepoRoot=$repoRoot",
    (Join-Path $PSScriptRoot 'ClashTray.iss')
)
& $iscc.Source @compilerArguments
if ($LASTEXITCODE -ne 0) { throw 'Failed to compile the rollback fixture.' }

$broken = Join-Path $fixture "ClashTray-$fixtureVersion-win-x64-Full.exe"
Invoke-SetupProcess -Path $broken -Name 'service-start-failure' -Arguments $installArguments -ExpectFailure
$failureLog = Get-Content -LiteralPath (Join-Path $results 'service-start-failure.log') -Raw
if (-not $failureLog.Contains('Rolling back changes.', [StringComparison]::Ordinal) -or
    -not $failureLog.Contains('installer rollback completed.', [StringComparison]::Ordinal)) {
    throw 'The faulty upgrade did not complete rollback.'
}
Assert-ServiceReady
$restored = Get-ItemProperty -LiteralPath $serviceKey
if ($restored.ImagePath -cne $oldImagePath -or $restored.Description -ne $serviceDescription) {
    throw 'Rollback did not retain the original service registration.'
}
foreach ($path in $oldHashes.Keys) {
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $oldHashes[$path]) {
        throw "Rollback did not restore the original file: $path"
    }
}

Invoke-SetupProcess -Path $noCet -Name 'successful-nocet-upgrade' -Arguments $installArguments
Assert-ServiceReady
if ((Get-ItemPropertyValue -LiteralPath $serviceKey -Name Description) -ne $serviceDescription) {
    throw 'The successful upgrade replaced service registration attributes.'
}

$uninstallers = @(Get-ChildItem -LiteralPath $installRoot -File -Filter 'unins*.exe')
if ($uninstallers.Count -ne 1) { throw 'Expected one installed uninstaller.' }
$runKeyPath = 'Software\Microsoft\Windows\CurrentVersion\Run'
$runKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($runKeyPath)
try {
    if ($runKey.GetValueNames() -contains 'ClashTray') { throw 'Expected no pre-existing startup registration in the fixture.' }
    $command = '"{0}" --startup' -f (Join-Path $installRoot 'App\ClashTray.App.exe')
    $runKey.SetValue('ClashTray',$command,[Microsoft.Win32.RegistryValueKind]::ExpandString)
    Invoke-SetupProcess -Path $uninstallers[0].FullName -Name 'silent-uninstall' -Uninstall
    if ($runKey.GetValueKind('ClashTray') -ne [Microsoft.Win32.RegistryValueKind]::ExpandString -or
        $runKey.GetValue('ClashTray',$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -cne $command) {
        throw 'Uninstall removed or changed a third-party startup registration.'
    }
    Invoke-SetupProcess -Path $full -Name 'reinstall-for-owned-startup' -Arguments $installArguments
    Assert-ServiceReady
    $runKey.SetValue('ClashTray',$command,[Microsoft.Win32.RegistryValueKind]::String)
    $secondUninstallers = @(Get-ChildItem -LiteralPath $installRoot -File -Filter 'unins*.exe')
    if ($secondUninstallers.Count -ne 1) { throw 'Expected exactly one uninstaller after reinstall.' }
    Invoke-SetupProcess -Path $secondUninstallers[0].FullName -Name 'uninstall-owned-startup' -Uninstall
    if ($runKey.GetValueNames() -contains 'ClashTray') { throw 'Uninstall left its own startup registration behind.' }
} finally {
    $runKey.Dispose()
}
if ((Test-Path -LiteralPath $serviceKey) -or (Test-Path -LiteralPath $serviceFile)) {
    throw 'Uninstall left the service registration or executable installed.'
}
if ((Get-Content -LiteralPath $userMarker -Raw).Trim() -ne 'keep') {
    throw 'Silent uninstall did not preserve user data.'
}
Write-Host 'Installer lifecycle verified with the actual Windows Service Control Manager.'
