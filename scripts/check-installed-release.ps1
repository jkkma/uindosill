<#
.SYNOPSIS
    Verify the two full Windows installers on a clean profile.
.DESCRIPTION
    After packaging, -CapturePayload records the publish trees' file digests in
    packaging/installer-payload.json so the large staging directories can be freed.
    The smoke run installs win at its default location, replaces it in place with
    win-cuda and then win, and uninstalls silently. It checks the per-user registration,
    release version, installed files, and preservation of a temporary user-data sentinel.
    Evidence is written to packaging/installer-smoke.json and installer-smoke-*.log.
    The replacements use the current release's version. A disposable Windows GitHub
    runner is the default. -AllowLocal opts a collision-free local profile into the smoke.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$')]
    [string] $Version,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string] $Commit,

    [string] $ReleaseDirectory = 'packaging/releases',
    [string] $PayloadDirectory = 'packaging',
    [string] $PayloadManifest = 'packaging/installer-payload.json',
    [string] $Output = 'packaging/installer-smoke.json',
    [switch] $CapturePayload,
    [switch] $AllowLocal
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-FullPath([string] $Path) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}

function Get-PayloadFiles([string] $Root) {
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -File -Force) {
        [IO.Path]::GetRelativePath($Root, $file.FullName).Replace('\', '/')
    }
}

function Get-Digest([string] $Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$channels = 'win', 'win-cuda'
$manifestPath = Get-FullPath $PayloadManifest
if ($CapturePayload) {
    $payload = [ordered]@{ version = $Version; commit = $Commit; channels = [ordered]@{} }
    foreach ($channel in $channels) {
        $publish = Join-Path (Get-FullPath $PayloadDirectory) "$channel/publish"
        $files = [ordered]@{}
        foreach ($relative in Get-PayloadFiles $publish | Sort-Object) {
            $files[$relative] = Get-Digest (Join-Path $publish $relative)
        }
        foreach ($required in 'Uindosill.exe', 'install-channel.txt', 'install-files.txt') {
            if (-not $files.Contains($required)) { throw "The $channel publish is missing $required." }
        }
        $payload.channels[$channel] = $files
        Write-Host "Recorded $($files.Count) staged $channel payload hashes."
    }
    $payload | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    return
}

if (-not $IsWindows -or -not [Environment]::Is64BitProcess -or ($env:GITHUB_ACTIONS -ne 'true' -and -not $AllowLocal)) {
    throw 'Installer smoke requires a clean Windows x64 profile. Use -AllowLocal to opt in locally.'
}

function Invoke-SmokeProcess([string] $Executable, [string[]] $Arguments, [int] $TimeoutSeconds) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill($true)
            [void] $process.WaitForExit(30000)
            throw "$Executable did not exit within $TimeoutSeconds seconds."
        }
        if ($process.ExitCode -ne 0) { throw "$Executable exited $($process.ExitCode)." }
    }
    finally { $process.Dispose() }
}

function Get-RegisteredUninstaller {
    $registration = Get-ItemProperty -LiteralPath $userKey
    if ($registration.DisplayVersion -cne $Version -or
        $registration.InstallLocation.TrimEnd('\') -ne $installRoot -or
        (Test-Path -LiteralPath $machineKey)) {
        throw 'The per-user Add or Remove Programs entry has the wrong version, location or scope.'
    }
    $uninstaller = $registration.UninstallString.Trim('"')
    if ([IO.Path]::GetDirectoryName($uninstaller) -ne $installRoot -or
        [IO.Path]::GetFileName($uninstaller) -notmatch '^unins[0-9]{3}\.exe$' -or
        -not [IO.File]::Exists($uninstaller)) {
        throw "The registered uninstaller is missing from $installRoot."
    }
    $uninstaller
}

function Remove-SmokeInstall([string] $Uninstaller, [string] $Log) {
    Invoke-SmokeProcess $Uninstaller ($silent + "/LOG=$Log") 120
    # Inno runs a copy from the temp directory to remove its own executable.
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ((Test-Path -LiteralPath $installRoot) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
    foreach ($path in @($installRoot, $userKey, $machineKey) + $shortcuts) {
        if (Test-Path -LiteralPath $path) { throw "Uninstall left $path." }
    }
}

function Get-LegacyRegistration {
    $key = Get-Item -LiteralPath $legacyKey -ErrorAction SilentlyContinue
    if ($key) {
        try {
            [ordered]@{
                location = $key.GetValue('InstallLocation')
                uninstall = $key.GetValue('UninstallString')
            }
        }
        finally { $key.Dispose() }
    }
}

$payload = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
if ($payload.version -cne $Version -or $payload.commit -cne $Commit) {
    throw 'The captured payload belongs to a different release or commit.'
}
$releaseRoot = Get-FullPath $ReleaseDirectory
foreach ($channel in $channels) {
    $installer = Join-Path $releaseRoot "UindosillDesktop-$channel-Setup.exe"
    if (-not [IO.File]::Exists($installer)) { throw "Missing release installer: $installer" }
}

$appData = [Environment]::GetFolderPath('LocalApplicationData')
$installRoot = Join-Path $appData 'Programs/UindosillDesktop'
$userDataRoot = Join-Path $appData 'Uindosill'
$legacyRoot = Join-Path $appData 'UindosillDesktop'
$shortcuts = @(
    Join-Path ([Environment]::GetFolderPath('Programs')) 'Uindosill.lnk'
    Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'Uindosill.lnk'
)
$uninstallKey = 'SOFTWARE/Microsoft/Windows/CurrentVersion/Uninstall'
$userKey = "HKCU:/$uninstallKey/UindosillDesktop_is1"
$machineKey = "HKLM:/$uninstallKey/UindosillDesktop_is1"
$legacyKey = "HKCU:/$uninstallKey/UindosillDesktop"
$legacyRegistration = Get-LegacyRegistration
foreach ($path in @($installRoot, $userDataRoot, $legacyRoot, $userKey, $machineKey) + $shortcuts) {
    if (Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue) {
        throw "Installer smoke needs a clean profile. This path already exists: $path"
    }
}
if ($legacyRegistration -and $legacyRegistration.location -and
    [IO.Directory]::Exists($legacyRegistration.location.Trim('"'))) {
    throw 'Installer smoke needs a clean profile. A legacy install is still registered.'
}

$outputPath = Get-FullPath $Output
$evidenceRoot = [IO.Path]::GetDirectoryName($outputPath)
[void] [IO.Directory]::CreateDirectory($evidenceRoot)
$silent = '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
$report = [ordered]@{ version = $Version; commit = $Commit; installs = @(); passed = $false }
$sentinel = Join-Path $userDataRoot 'installer-smoke-keep.txt'
$sentinelText = 'Installer checks must preserve user data.'
$previousDataRoot = $env:UINDOSILL_USER_DATA_DIR
$uninstaller = $null
$createdUserDataRoot = $false
try {
    New-Item -ItemType Directory -Path $userDataRoot | Out-Null
    $createdUserDataRoot = $true
    [IO.File]::WriteAllText($sentinel, $sentinelText)
    $env:UINDOSILL_USER_DATA_DIR = $userDataRoot
    foreach ($step in 'install-win', 'replace-win-cuda', 'replace-win') {
        $channel = $step.Substring($step.IndexOf('-') + 1)
        $installer = Join-Path $releaseRoot "UindosillDesktop-$channel-Setup.exe"
        $installLog = Join-Path $evidenceRoot "installer-smoke-$step.log"
        Invoke-SmokeProcess $installer ($silent + '/SP-' + "/LOG=$installLog") 300
        $uninstaller = Get-RegisteredUninstaller

        $app = Join-Path $installRoot 'Uindosill.exe'
        $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($app)
        if (($versionInfo.ProductVersion -split '\+')[0] -cne $Version) {
            throw "Installed application reports $($versionInfo.ProductVersion), expected $Version."
        }
        $channelMarker = (Get-Content -Raw -LiteralPath (Join-Path $installRoot 'install-channel.txt')).Trim()
        if ($channelMarker -cne $channel) { throw "Installed channel is '$channelMarker', expected '$channel'." }
        foreach ($shortcut in $shortcuts) {
            if (-not [IO.File]::Exists($shortcut)) { throw "Install did not create $shortcut." }
        }

        $expected = $payload.channels[$channel]
        foreach ($relative in $expected.Keys) {
            $actualHash = Get-Digest (Join-Path $installRoot $relative)
            if ($actualHash -ne $expected[$relative]) { throw "Installed $relative differs from the $channel publish." }
        }
        foreach ($relative in Get-PayloadFiles $installRoot) {
            if ($relative -notmatch '^unins[0-9]{3}\.(exe|dat)$' -and -not $expected.Contains($relative)) {
                throw "The $channel installation contains an unexpected file: $relative."
            }
        }
        if ([IO.File]::ReadAllText($sentinel) -cne $sentinelText) { throw 'Setup changed the user-data sentinel.' }
        $report.installs += [ordered]@{
            step = $step; channel = $channel; location = $installRoot
            productVersion = $versionInfo.ProductVersion; verifiedFiles = $expected.Count
        }
        Write-Host "$step matched its publish and preserved user data."
    }
    Remove-SmokeInstall $uninstaller (Join-Path $evidenceRoot 'installer-smoke-uninstall.log')
    if ([IO.File]::ReadAllText($sentinel) -cne $sentinelText) { throw 'Uninstall changed the user-data sentinel.' }
    $legacyAfter = Get-LegacyRegistration
    if (($legacyRegistration | ConvertTo-Json -Compress) -cne ($legacyAfter | ConvertTo-Json -Compress)) {
        throw 'The install cycle changed the legacy Add or Remove Programs registration.'
    }
    $report['userDataPreserved'] = $true
    $report.passed = $true
    Write-Host 'Silent uninstall removed the program and preserved user data.'
}
catch {
    $report['error'] = $_.Exception.Message
    # The clean-profile check preceded setup. Remove only the smoke install registered here.
    if ($uninstaller -and [IO.File]::Exists($uninstaller)) {
        try { Remove-SmokeInstall $uninstaller (Join-Path $evidenceRoot 'installer-smoke-cleanup.log') }
        catch { Write-Warning "Smoke cleanup could not uninstall $installRoot. $($_.Exception.Message)" }
    }
    throw
}
finally {
    $env:UINDOSILL_USER_DATA_DIR = $previousDataRoot
    if ($createdUserDataRoot) {
        [IO.File]::Delete($sentinel)
        if ([IO.Directory]::Exists($userDataRoot) -and -not [IO.Directory]::GetFileSystemEntries($userDataRoot).Length) {
            [IO.Directory]::Delete($userDataRoot)
        }
    }
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $outputPath -Encoding utf8
}
