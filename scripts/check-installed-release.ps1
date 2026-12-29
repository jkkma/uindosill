<#
.SYNOPSIS
    Verify the two full Windows installers and in-place v1.0.3 migrations on a clean profile.
.DESCRIPTION
    After packaging, -CapturePayload records the publish trees' file digests in
    packaging/installer-payload.json so the large staging directories can be freed.

    The smoke run first exercises the newly built release (win -> win-cuda -> win, then silent
    uninstall) and verifies per-user registration, release version, exact payload digests, and
    preservation of user data.

    On disposable GitHub-hosted Windows runners, the script then exercises live in-place
    upgrades from both published v1.0.3 channels (win and win-cuda) to their matching new
    release. Each baseline installer is downloaded one at a time from the public v1.0.3 release
    with strict size and SHA-256 verification, deleted right after installing v1.0.3, upgraded
    via the exact v1.0.3 in-app /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTAPP /DIR=...
    handoff (without /LOG so Setup's TEMP auto-log is captured for CI diagnostics), verified
    to reopen a responsive Uindosill.exe UI from the exact install path and stop cleanly,
    checked for exact payload digests, registration, channel, version, retired Parakeet cleanup
    and preserved user data, and uninstalled cleanly.

    Evidence is written to packaging/installer-smoke.json and packaging/installer-smoke-*.log.
    -AllowLocal opts a collision-free local profile into the local smoke (without hosted-only
    v1.0.3 migration downloads). -SelfCheck runs offline synthetic verification of pins, URL
    rules, digest checks, payload/artifact guards and user-data checks in a temp folder.
#>
[CmdletBinding(DefaultParameterSetName = 'Smoke')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Smoke')]
    [Parameter(Mandatory, ParameterSetName = 'Capture')]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$')]
    [string] $Version,

    [Parameter(Mandatory, ParameterSetName = 'Smoke')]
    [Parameter(Mandatory, ParameterSetName = 'Capture')]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string] $Commit,

    [Parameter(ParameterSetName = 'Smoke')]
    [Parameter(ParameterSetName = 'Capture')]
    [string] $ReleaseDirectory = 'packaging/releases',

    [Parameter(ParameterSetName = 'Smoke')]
    [Parameter(ParameterSetName = 'Capture')]
    [string] $PayloadDirectory = 'packaging',

    [Parameter(ParameterSetName = 'Smoke')]
    [Parameter(ParameterSetName = 'Capture')]
    [string] $PayloadManifest = 'packaging/installer-payload.json',

    [Parameter(ParameterSetName = 'Smoke')]
    [string] $Output = 'packaging/installer-smoke.json',

    [Parameter(Mandatory, ParameterSetName = 'Capture')]
    [switch] $CapturePayload,

    [Parameter(ParameterSetName = 'Smoke')]
    [switch] $AllowLocal,

    [Parameter(ParameterSetName = 'Smoke')]
    [switch] $SkipMigration,

    [Parameter(Mandatory, ParameterSetName = 'SelfCheck')]
    [switch] $SelfCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$channels = 'win', 'win-cuda'
$retiredParakeetModelFile = 'tdt-0.6b-v3-f16.gguf'
$baselineVersion = '1.0.3'
$baselineBaseUrl = "https://github.com/jkkma/uindosill/releases/download/v$baselineVersion"
$baselinePins = [ordered]@{
    win        = [ordered]@{
        fileName = 'UindosillDesktop-win-Setup.exe'
        url      = "$baselineBaseUrl/UindosillDesktop-win-Setup.exe"
        bytes    = [long] 657366944
        sha256   = '50b8c6a65611fcedc10d6bf6347d8f658a906cc33397a52b10de33632d38396c'
    }
    'win-cuda' = [ordered]@{
        fileName = 'UindosillDesktop-win-cuda-Setup.exe'
        url      = "$baselineBaseUrl/UindosillDesktop-win-cuda-Setup.exe"
        bytes    = [long] 1754074934
        sha256   = '42f415b9595dc28d95c1ad5c850077612f0f05a22651e6b840416c8c5462857b'
    }
}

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

function Test-AllowedDownloadUri([Uri] $Uri, [bool] $InitialRequest) {
    if ($null -eq $Uri -or -not $Uri.IsAbsoluteUri) { return $false }
    if ($Uri.Scheme -cne 'https' -or -not $Uri.IsDefaultPort -or $Uri.UserInfo.Length -ne 0 -or $Uri.Fragment.Length -ne 0) {
        return $false
    }
    if ($InitialRequest) {
        return $Uri.Host -ceq 'github.com' -and $Uri.Query.Length -eq 0 -and
            $Uri.AbsolutePath -clike "/jkkma/uindosill/releases/download/v$baselineVersion/UindosillDesktop-*-Setup.exe"
    }
    return $Uri.Host -cin @('release-assets.githubusercontent.com', 'objects.githubusercontent.com')
}

function Assert-PinnedFile([string] $Path, [long] $ExpectedBytes, [string] $ExpectedSha256) {
    if (-not [IO.File]::Exists($Path)) {
        throw "Pinned installer file is missing: $Path"
    }
    $actualBytes = (Get-Item -LiteralPath $Path).Length
    if ($actualBytes -ne $ExpectedBytes) {
        throw "Downloaded file $Path has size $actualBytes bytes, expected $ExpectedBytes bytes."
    }
    $actualSha256 = Get-Digest $Path
    if ($actualSha256 -cne $ExpectedSha256.ToLowerInvariant()) {
        throw "Downloaded file $Path has SHA-256 $actualSha256, expected $ExpectedSha256."
    }
}

function Get-FreeSpaceBytes([string] $Path) {
    $root = [IO.Path]::GetPathRoot((Get-FullPath $Path))
    if ([string]::IsNullOrEmpty($root)) {
        throw "Could not determine drive root for $Path."
    }
    ([IO.DriveInfo]::new($root)).AvailableFreeSpace
}

function Assert-DiskSpace([string] $Path, [long] $RequiredBytes, [string] $Purpose) {
    $free = Get-FreeSpaceBytes $Path
    $freeGb = [math]::Round($free / 1GB, 2)
    $needGb = [math]::Round($RequiredBytes / 1GB, 2)
    Write-Host "Disk check ($Purpose) on $([IO.Path]::GetPathRoot((Get-FullPath $Path))): $freeGb GB free (need at least $needGb GB)."
    if ($free -lt $RequiredBytes) {
        throw "Insufficient disk space for $Purpose at ${Path}: $freeGb GB free, need at least $needGb GB."
    }
}

function Select-DownloadScratchRoot([long] $ExpectedBytes) {
    $candidates = [Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
        $candidates.Add($env:RUNNER_TEMP)
    }
    $candidates.Add([IO.Path]::GetTempPath())
    $best = $null
    $bestFree = [long] -1
    foreach ($candidate in $candidates | Select-Object -Unique) {
        if (-not [IO.Directory]::Exists($candidate)) { continue }
        $free = Get-FreeSpaceBytes $candidate
        if ($free -gt $bestFree) {
            $bestFree = $free
            $best = $candidate
        }
    }
    if (-not $best) {
        throw 'Could not locate a temporary directory for baseline downloads.'
    }
    Assert-DiskSpace $best ($ExpectedBytes + 512MB) 'baseline installer download'
    $best
}

function Get-PinnedInstaller([hashtable] $Pin, [string] $Destination) {
    $initialUri = [Uri]::new([string] $Pin.url)
    if (-not (Test-AllowedDownloadUri $initialUri $true)) {
        throw "Refusing baseline download URL outside the pinned public v$baselineVersion release: $($Pin.url)"
    }
    $expectedBytes = [long] $Pin.bytes
    $expectedSha256 = [string] $Pin.sha256
    $maxAttempts = 4
    $readTimeoutMs = 60000
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromMinutes(10)
    $parentDir = [IO.Path]::GetDirectoryName($Destination)
    [void] [IO.Directory]::CreateDirectory($parentDir)
    $buffer = [byte[]]::new(131072)
    $received = [long] 0

    try {
        if ([IO.File]::Exists($Destination)) { [IO.File]::Delete($Destination) }
        $file = [IO.FileStream]::new(
            $Destination,
            [IO.FileMode]::CreateNew,
            [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None,
            65536,
            [IO.FileOptions]::SequentialScan)
        try {
            for ($attempt = 1; $attempt -le $maxAttempts -and $received -lt $expectedBytes; $attempt++) {
                $response = $null
                try {
                    $uri = $initialUri
                    for ($hop = 0; $hop -le 5; $hop++) {
                        $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $uri)
                        $request.Headers.UserAgent.ParseAdd('UindosillReleaseSmoke/1.0')
                        if ($received -gt 0) {
                            $request.Headers.Range = [System.Net.Http.Headers.RangeHeaderValue]::new($received, $null)
                        }
                        try {
                            $candidate = $client.SendAsync(
                                $request,
                                [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
                        }
                        finally {
                            $request.Dispose()
                        }

                        $code = [int] $candidate.StatusCode
                        if ($code -in @(301, 302, 303, 307, 308)) {
                            $location = $candidate.Headers.Location
                            $candidate.Dispose()
                            if ($null -eq $location) {
                                throw 'Baseline download redirect had no Location header.'
                            }
                            $next = [Uri]::new($uri, $location)
                            if (-not (Test-AllowedDownloadUri $next $false)) {
                                throw "Refusing baseline download redirect to untrusted origin: $next"
                            }
                            $uri = $next
                            continue
                        }

                        $response = $candidate
                        break
                    }

                    if ($null -eq $response) {
                        throw 'Too many redirects while downloading baseline installer.'
                    }

                    $status = $response.StatusCode
                    if ($status -eq [System.Net.HttpStatusCode]::RequestedRangeNotSatisfiable -and $received -gt 0) {
                        $file.SetLength(0)
                        $file.Position = 0
                        $received = 0
                        if ($attempt -eq $maxAttempts) {
                            throw 'Baseline download could not resume after HTTP 416.'
                        }
                        Start-Sleep -Seconds $attempt
                        continue
                    }

                    if ($status -eq [System.Net.HttpStatusCode]::PartialContent) {
                        $range = $response.Content.Headers.ContentRange
                        if ($received -le 0 -or $null -eq $range -or -not $range.HasRange -or -not $range.HasLength -or
                            $range.From -ne $received -or $range.Length -ne $expectedBytes -or $range.To -ne ($expectedBytes - 1)) {
                            throw "Baseline resume returned unexpected Content-Range: $range"
                        }
                    }
                    elseif ($status -eq [System.Net.HttpStatusCode]::OK) {
                        if ($null -ne $response.Content.Headers.ContentLength -and
                            $response.Content.Headers.ContentLength -ne $expectedBytes) {
                            throw "Baseline Content-Length $($response.Content.Headers.ContentLength) differs from pinned $expectedBytes."
                        }
                        if ($received -gt 0) {
                            $file.SetLength(0)
                            $file.Position = 0
                            $received = 0
                        }
                    }
                    else {
                        throw "Baseline download failed with HTTP $([int] $status) from $uri."
                    }

                    $body = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
                    try {
                        while ($true) {
                            $cts = [Threading.CancellationTokenSource]::new($readTimeoutMs)
                            try {
                                $count = $body.ReadAsync($buffer, 0, $buffer.Length, $cts.Token).GetAwaiter().GetResult()
                            }
                            catch [OperationCanceledException] {
                                throw [TimeoutException]::new("Baseline download stalled for $($readTimeoutMs / 1000)s.")
                            }
                            finally {
                                $cts.Dispose()
                            }
                            if ($count -eq 0) { break }
                            $received += $count
                            if ($received -gt $expectedBytes) {
                                throw "Baseline download exceeded pinned size $expectedBytes bytes."
                            }
                            $file.Write($buffer, 0, $count)
                        }
                    }
                    finally {
                        $body.Dispose()
                    }
                }
                catch {
                    $received = $file.Position
                    if ($attempt -ge $maxAttempts -or $_.Exception.Message -like 'Refusing baseline download*' -or
                        $_.Exception.Message -like '*exceeded pinned size*' -or $_.Exception.Message -like '*differs from pinned*') {
                        throw
                    }
                    Write-Warning "Baseline download attempt $attempt/$maxAttempts interrupted at $received/$expectedBytes bytes: $($_.Exception.Message)"
                    Start-Sleep -Seconds ($attempt * 2)
                }
                finally {
                    if ($null -ne $response) { $response.Dispose() }
                }
            }
        }
        finally {
            $file.Dispose()
        }

        Assert-PinnedFile -Path $Destination -ExpectedBytes $expectedBytes -ExpectedSha256 $expectedSha256
    }
    catch {
        if ([IO.File]::Exists($Destination)) {
            [IO.File]::Delete($Destination)
        }
        throw
    }
    finally {
        $client.Dispose()
        $handler.Dispose()
    }
}

function Assert-CleanInstallArtifacts(
    [string] $InstallRoot,
    [string] $Channel,
    [hashtable] $ExpectedFiles,
    [switch] $ForbidParakeetBinary) {
    foreach ($leftover in 'install-staging', 'install-backup', 'install-files.pending', 'install-files.pending.tmp') {
        $path = Join-Path $InstallRoot $leftover
        if (Test-Path -LiteralPath $path) {
            throw "The $Channel installation left installer artifact behind: $leftover."
        }
    }

    if ($ForbidParakeetBinary) {
        $staleParakeet = @(Get-ChildItem -LiteralPath $InstallRoot -Recurse -File -Force -Filter 'parakeet.dll')
        if ($staleParakeet.Count -gt 0) {
            $names = ($staleParakeet | ForEach-Object { [IO.Path]::GetRelativePath($InstallRoot, $_.FullName) }) -join ', '
            throw "Retired Parakeet binary remained after upgrade to ${Channel}: $names."
        }
    }

    foreach ($relative in $ExpectedFiles.Keys) {
        $full = Join-Path $InstallRoot $relative
        if (-not [IO.File]::Exists($full)) {
            throw "The $Channel installation is missing $relative."
        }
        $actualHash = Get-Digest $full
        if ($actualHash -cne $ExpectedFiles[$relative]) {
            throw "Installed $relative differs from the $Channel publish."
        }
    }

    foreach ($relative in Get-PayloadFiles $InstallRoot) {
        if ($relative -notmatch '^unins[0-9]{3}\.(exe|dat)$' -and -not $ExpectedFiles.Contains($relative)) {
            throw "The $Channel installation contains an unexpected file: $relative."
        }
    }

    foreach ($folder in Get-ChildItem -LiteralPath $InstallRoot -Recurse -Directory -Force) {
        $isReparse = ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0
        if (-not $isReparse -and [IO.Directory]::GetFileSystemEntries($folder.FullName).Length -eq 0) {
            throw "The $Channel installation left an empty directory behind: $([IO.Path]::GetRelativePath($InstallRoot, $folder.FullName))."
        }
    }
}

function Test-GitHubHostedRunner([string] $GitHubActions, [string] $RunnerEnvironment) {
    return ($GitHubActions -ceq 'true') -and ($RunnerEnvironment -ceq 'github-hosted')
}

function Initialize-MigrationUserData([string] $DataRoot, [string] $SentinelText, [string] $RetiredModelText) {
    # Never recursively delete the production user-data directory; only create/overwrite the
    # explicit smoke fixture files inside it.
    $modelsDir = Join-Path $DataRoot 'models'
    [void] [IO.Directory]::CreateDirectory($modelsDir)

    $sentinelPath = Join-Path $DataRoot 'installer-smoke-keep.txt'
    [IO.File]::WriteAllText($sentinelPath, $SentinelText)

    $settingsPath = Join-Path $DataRoot 'settings.json'
    $settingsJson = ([ordered]@{
        checkForUpdatesOnLaunch     = $false
        cudaPackAutoInstallDeclined = $true
    } | ConvertTo-Json)
    [IO.File]::WriteAllText($settingsPath, $settingsJson)

    $retiredModelPath = Join-Path $modelsDir $retiredParakeetModelFile
    [IO.File]::WriteAllText($retiredModelPath, $RetiredModelText)

    [ordered]@{
        modelsDir        = $modelsDir
        sentinelPath     = $sentinelPath
        settingsPath     = $settingsPath
        retiredModelPath = $retiredModelPath
        retiredModelHash = Get-Digest $retiredModelPath
    }
}

function Remove-SmokeUserDataFiles([string] $DataRoot, [string[]] $KnownFiles, [string[]] $KnownSubdirs = @()) {
    foreach ($file in $KnownFiles | Select-Object -Unique) {
        if (-not [string]::IsNullOrWhiteSpace($file) -and [IO.File]::Exists($file)) {
            [IO.File]::Delete($file)
        }
    }
    foreach ($subdir in $KnownSubdirs | Select-Object -Unique) {
        if (-not [string]::IsNullOrWhiteSpace($subdir) -and [IO.Directory]::Exists($subdir) -and
            [IO.Directory]::GetFileSystemEntries($subdir).Length -eq 0) {
            [IO.Directory]::Delete($subdir)
        }
    }
    if ([IO.Directory]::Exists($DataRoot) -and [IO.Directory]::GetFileSystemEntries($DataRoot).Length -eq 0) {
        [IO.Directory]::Delete($DataRoot)
    }
}

function Assert-MigrationUserDataIntact([hashtable] $Fixture, [string] $SentinelText, [string] $Phase) {
    if (-not [IO.File]::Exists($Fixture.sentinelPath) -or [IO.File]::ReadAllText($Fixture.sentinelPath) -cne $SentinelText) {
        throw "$Phase changed or removed the user-data sentinel."
    }
    if (-not [IO.File]::Exists($Fixture.settingsPath)) {
        throw "$Phase removed settings.json."
    }
    $parsedSettings = Get-Content -LiteralPath $Fixture.settingsPath -Raw | ConvertFrom-Json
    if ($parsedSettings.checkForUpdatesOnLaunch -ne $false -or $parsedSettings.cudaPackAutoInstallDeclined -ne $true) {
        throw "$Phase modified saved user preferences in settings.json."
    }
    if (-not [IO.File]::Exists($Fixture.retiredModelPath) -or (Get-Digest $Fixture.retiredModelPath) -cne $Fixture.retiredModelHash) {
        throw "$Phase changed or removed the retired Parakeet model in user data ($retiredParakeetModelFile)."
    }
}

function Register-NativeWindowHelper {
    if (-not $IsWindows -or ('UindosillReleaseSmoke.NativeWindow' -as [type])) {
        return
    }
    Add-Type -Namespace UindosillReleaseSmoke -Name NativeWindow -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)]
public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

[DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
[DllImport("user32.dll")] public static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out UIntPtr result);
[DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
[DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);
[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, System.Text.StringBuilder exeName, ref int size);
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(IntPtr handle);

public static string TryGetProcessPath(int processId)
{
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
    if (handle == IntPtr.Zero)
        return null;
    try
    {
        var sb = new System.Text.StringBuilder(1024);
        int size = sb.Capacity;
        return QueryFullProcessImageNameW(handle, 0, sb, ref size) ? sb.ToString(0, size) : null;
    }
    finally
    {
        CloseHandle(handle);
    }
}

public static IntPtr FindVisibleWindow(int processId, out string title)
{
    IntPtr found = IntPtr.Zero;
    string foundTitle = string.Empty;
    EnumWindows((hwnd, _) =>
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if ((int)pid != processId || !IsWindowVisible(hwnd))
            return true;
        if (!GetWindowRect(hwnd, out RECT rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            return true;
        var sb = new System.Text.StringBuilder(256);
        int len = GetWindowText(hwnd, sb, sb.Capacity);
        if (len <= 0)
            return true;
        string text = sb.ToString();
        if (text.IndexOf("Uindosill", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            found = hwnd;
            foundTitle = text;
            return false;
        }
        return true;
    }, IntPtr.Zero);
    title = foundTitle;
    return found;
}

public static bool IsResponsive(IntPtr hwnd, uint timeoutMs)
{
    const uint WM_NULL = 0x0000;
    const uint SMTO_ABORTIFHUNG = 0x0002;
    return SendMessageTimeoutW(hwnd, WM_NULL, UIntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, timeoutMs, out _) != IntPtr.Zero;
}

public static bool RequestClose(IntPtr hwnd)
{
    const uint WM_CLOSE = 0x0010;
    return PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
}
'@
}

function Close-ProcessWindowCleanly([Diagnostics.Process] $Process, [IntPtr] $WindowHandle, [int] $TimeoutSeconds) {
    $exitCode = $null
    try {
        # Retain a live OS process handle before posting WM_CLOSE so Process.ExitCode stays
        # populated for both Process.Start and Get-Process-discovered instances.
        $safeHandle = $Process.SafeHandle
        if ($null -eq $safeHandle -or $safeHandle.IsInvalid) {
            throw "Could not retain a valid process handle for PID $($Process.Id) before closing."
        }
        if (-not [UindosillReleaseSmoke.NativeWindow]::RequestClose($WindowHandle)) {
            throw "Could not post WM_CLOSE to PID $($Process.Id)."
        }
        if (-not $Process.WaitForExit($TimeoutSeconds * 1000)) {
            $Process.Kill($true)
            [void] $Process.WaitForExit(15000)
            throw "Uindosill.exe (PID $($Process.Id)) did not exit cleanly after WM_CLOSE within $TimeoutSeconds seconds."
        }
        $Process.Refresh()
        $exitCode = $Process.ExitCode
        if ($null -eq $exitCode -or $exitCode -ne 0) {
            $reported = if ($null -eq $exitCode) { '<unavailable>' } else { [string] $exitCode }
            throw "Uindosill.exe (PID $($Process.Id)) exited with code $reported on clean close."
        }
        return [int] $exitCode
    }
    finally {
        $Process.Dispose()
    }
}

function Copy-LatestSetupAutoLog([string] $TempDirectory, [string[]] $PreviousLogs, [DateTime] $StartedUtc, [string] $Destination) {
    $candidates = @(
        Get-ChildItem -LiteralPath $TempDirectory -File -Filter 'Setup Log *.txt' -ErrorAction SilentlyContinue |
            Where-Object { ($_.FullName -notin $PreviousLogs) -or ($_.LastWriteTimeUtc -ge $StartedUtc) } |
            Sort-Object LastWriteTimeUtc -Descending
    )
    if ($candidates.Count -eq 0) {
        return $null
    }

    $source = $candidates[0].FullName
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ($true) {
        try {
            $sourceStream = [IO.FileStream]::new(
                $source,
                [IO.FileMode]::Open,
                [IO.FileAccess]::Read,
                [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
            try {
                $destStream = [IO.FileStream]::new($Destination, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
                try { $sourceStream.CopyTo($destStream) }
                finally { $destStream.Dispose() }
            }
            finally { $sourceStream.Dispose() }
            return $source
        }
        catch [IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 150
        }
    }
}

function Invoke-SelfCheck {
    Write-Host 'Running offline synthetic self-check of scripts/check-installed-release.ps1...'

    # 1. Verify pinned baseline metadata and URL allowlist rules.
    foreach ($channel in $channels) {
        if (-not $baselinePins.Contains($channel)) { throw "Missing v$baselineVersion baseline pin for $channel." }
        $pin = $baselinePins[$channel]
        if ([long] $pin.bytes -le 0) { throw "Invalid pinned size for $channel." }
        if ($pin.sha256 -notmatch '^[0-9a-f]{64}$') { throw "Invalid pinned SHA-256 for $channel." }
        if (-not (Test-AllowedDownloadUri ([Uri]::new($pin.url)) $true)) {
            throw "Pinned URL failed allowlist validation for $channel."
        }
    }
    if ($baselinePins['win'].bytes -ne 657366944 -or
        $baselinePins['win'].sha256 -cne '50b8c6a65611fcedc10d6bf6347d8f658a906cc33397a52b10de33632d38396c') {
        throw 'win v1.0.3 pin mismatch.'
    }
    if ($baselinePins['win-cuda'].bytes -ne 1754074934 -or
        $baselinePins['win-cuda'].sha256 -cne '42f415b9595dc28d95c1ad5c850077612f0f05a22651e6b840416c8c5462857b') {
        throw 'win-cuda v1.0.3 pin mismatch.'
    }
    foreach ($badUrl in @(
            'http://github.com/jkkma/uindosill/releases/download/v1.0.3/UindosillDesktop-win-Setup.exe',
            'https://evil.invalid/jkkma/uindosill/releases/download/v1.0.3/UindosillDesktop-win-Setup.exe',
            'https://user:pass@github.com/jkkma/uindosill/releases/download/v1.0.3/UindosillDesktop-win-Setup.exe'
        )) {
        if (Test-AllowedDownloadUri ([Uri]::new($badUrl)) $true) {
            throw "Allowlist accepted unsafe initial URL: $badUrl"
        }
    }
    if (-not (Test-AllowedDownloadUri ([Uri]::new('https://release-assets.githubusercontent.com/x?sig=1')) $false)) {
        throw 'Allowlist rejected GitHub release-assets redirect.'
    }
    if (Test-AllowedDownloadUri ([Uri]::new('https://evil.invalid/Setup.exe')) $false) {
        throw 'Allowlist accepted untrusted redirect host.'
    }

    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('uindosill-smoke-selfcheck-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
    [void] [IO.Directory]::CreateDirectory($scratch)
    try {
        # 2. Verify pin enforcement rejects bad size and bad SHA-256.
        $dummy = Join-Path $scratch 'dummy.bin'
        [IO.File]::WriteAllText($dummy, 'synthetic-pin-check')
        $goodLen = (Get-Item -LiteralPath $dummy).Length
        $goodHash = Get-Digest $dummy
        Assert-PinnedFile -Path $dummy -ExpectedBytes $goodLen -ExpectedSha256 $goodHash

        $caughtSize = $false
        try { Assert-PinnedFile -Path $dummy -ExpectedBytes ($goodLen + 1) -ExpectedSha256 $goodHash } catch { $caughtSize = $true }
        if (-not $caughtSize) { throw 'Assert-PinnedFile did not reject a wrong byte size.' }

        $caughtHash = $false
        try { Assert-PinnedFile -Path $dummy -ExpectedBytes $goodLen -ExpectedSha256 ('0' * 64) } catch { $caughtHash = $true }
        if (-not $caughtHash) { throw 'Assert-PinnedFile did not reject a wrong SHA-256.' }

        # 3. Verify install-tree checks catch staging, backup, pending, parakeet.dll, extra files and empty dirs.
        $installDir = Join-Path $scratch 'install'
        [void] [IO.Directory]::CreateDirectory((Join-Path $installDir 'native/win-x64/asr'))
        $expected = [ordered]@{}
        foreach ($rel in 'Uindosill.exe', 'install-channel.txt', 'install-files.txt', 'native/win-x64/asr/transcribe.dll') {
            $full = Join-Path $installDir $rel
            [IO.File]::WriteAllText($full, "content:$rel")
            $expected[$rel] = Get-Digest $full
        }
        [IO.File]::WriteAllText((Join-Path $installDir 'unins000.exe'), 'unins')
        [IO.File]::WriteAllText((Join-Path $installDir 'unins000.dat'), 'dat')
        Assert-CleanInstallArtifacts -InstallRoot $installDir -Channel 'win' -ExpectedFiles $expected -ForbidParakeetBinary

        foreach ($artifact in 'install-staging', 'install-backup') {
            $dir = Join-Path $installDir $artifact
            [void] [IO.Directory]::CreateDirectory($dir)
            $caught = $false
            try { Assert-CleanInstallArtifacts -InstallRoot $installDir -Channel 'win' -ExpectedFiles $expected -ForbidParakeetBinary } catch { $caught = $true }
            [IO.Directory]::Delete($dir)
            if (-not $caught) { throw "Assert-CleanInstallArtifacts failed to reject $artifact." }
        }
        foreach ($pendingFile in 'install-files.pending', 'install-files.pending.tmp') {
            $pf = Join-Path $installDir $pendingFile
            [IO.File]::WriteAllText($pf, 'pending')
            $caught = $false
            try { Assert-CleanInstallArtifacts -InstallRoot $installDir -Channel 'win' -ExpectedFiles $expected -ForbidParakeetBinary } catch { $caught = $true }
            [IO.File]::Delete($pf)
            if (-not $caught) { throw "Assert-CleanInstallArtifacts failed to reject $pendingFile." }
        }
        $staleParakeetPath = Join-Path $installDir 'native/win-x64/asr/parakeet.dll'
        [IO.File]::WriteAllText($staleParakeetPath, 'old-engine')
        $caughtParakeet = $false
        try { Assert-CleanInstallArtifacts -InstallRoot $installDir -Channel 'win' -ExpectedFiles $expected -ForbidParakeetBinary } catch { $caughtParakeet = $true }
        [IO.File]::Delete($staleParakeetPath)
        if (-not $caughtParakeet) { throw 'Assert-CleanInstallArtifacts failed to reject stale parakeet.dll.' }

        # 4. Verify hosted-runner gating rejects blank, null, or self-hosted RUNNER_ENVIRONMENT.
        if (-not (Test-GitHubHostedRunner 'true' 'github-hosted')) {
            throw 'Test-GitHubHostedRunner rejected github-hosted.'
        }
        foreach ($pair in @(
                @('true', ''),
                @('true', $null),
                @('true', 'self-hosted'),
                @('false', 'github-hosted'),
                @('', 'github-hosted')
            )) {
            if (Test-GitHubHostedRunner $pair[0] $pair[1]) {
                throw "Test-GitHubHostedRunner unexpectedly accepted ($($pair[0]), $($pair[1]))."
            }
        }

        # 5. Verify user-data staging, preservation checks, and non-recursive cleanup.
        $dataDir = Join-Path $scratch 'userdata'
        $fixture = Initialize-MigrationUserData -DataRoot $dataDir -SentinelText 'keep-me' -RetiredModelText 'retired-parakeet-sentinel'
        Assert-MigrationUserDataIntact -Fixture $fixture -SentinelText 'keep-me' -Phase 'SelfCheck'
        [IO.File]::WriteAllText($fixture.retiredModelPath, 'mutated')
        $caughtModel = $false
        try { Assert-MigrationUserDataIntact -Fixture $fixture -SentinelText 'keep-me' -Phase 'SelfCheck' } catch { $caughtModel = $true }
        if (-not $caughtModel) { throw 'Assert-MigrationUserDataIntact failed to detect modified retired model.' }

        # Non-recursive cleanup must preserve any extra file written by the app and only delete empty folders.
        $appExtraFile = Join-Path $dataDir 'app-written.txt'
        [IO.File]::WriteAllText($appExtraFile, 'written-by-app')
        Remove-SmokeUserDataFiles -DataRoot $dataDir `
            -KnownFiles @($fixture.sentinelPath, $fixture.settingsPath, $fixture.retiredModelPath) `
            -KnownSubdirs @($fixture.modelsDir)
        if (-not [IO.File]::Exists($appExtraFile) -or [IO.File]::Exists($fixture.sentinelPath) -or [IO.Directory]::Exists($fixture.modelsDir)) {
            throw 'Remove-SmokeUserDataFiles did not preserve extra app file while removing known fixtures.'
        }
        [IO.File]::Delete($appExtraFile)
        Remove-SmokeUserDataFiles -DataRoot $dataDir -KnownFiles @()
        if ([IO.Directory]::Exists($dataDir)) {
            throw 'Remove-SmokeUserDataFiles did not remove an empty data directory.'
        }

        # 6. Verify TEMP auto-log capture selects only the newly written Inno Setup log.
        $tempLogs = Join-Path $scratch 'temp-logs'
        [void] [IO.Directory]::CreateDirectory($tempLogs)
        $oldLog = Join-Path $tempLogs 'Setup Log 2026-01-01 #001.txt'
        [IO.File]::WriteAllText($oldLog, 'old-log')
        [IO.File]::SetLastWriteTimeUtc($oldLog, [DateTime]::UtcNow.AddMinutes(-10))
        $before = @($oldLog)
        $started = [DateTime]::UtcNow.AddSeconds(-1)
        $newLog = Join-Path $tempLogs 'Setup Log 2026-12-28 #002.txt'
        [IO.File]::WriteAllText($newLog, 'new-auto-log')
        $copiedTo = Join-Path $scratch 'captured-upgrade.log'
        $picked = Copy-LatestSetupAutoLog -TempDirectory $tempLogs -PreviousLogs $before -StartedUtc $started -Destination $copiedTo
        if ($picked -ne $newLog -or [IO.File]::ReadAllText($copiedTo) -cne 'new-auto-log') {
            throw 'Copy-LatestSetupAutoLog did not capture the newly created Setup auto-log.'
        }

        # 7. Verify disk-space query, Windows P/Invoke helper, and clean-close exit-code capture
        #    for both Process.Start and Get-Process-discovered children using harmless pwsh helpers.
        Assert-DiskSpace $scratch 1KB 'self-check'
        if ($IsWindows) {
            Register-NativeWindowHelper
            $selfPath = [UindosillReleaseSmoke.NativeWindow]::TryGetProcessPath($PID)
            if ([string]::IsNullOrWhiteSpace($selfPath) -or
                ([IO.Path]::GetFullPath($selfPath) -ine [IO.Path]::GetFullPath([Environment]::ProcessPath))) {
                throw "TryGetProcessPath($PID) returned '$selfPath', expected '$([Environment]::ProcessPath)'."
            }

            $probeCs = Join-Path $scratch 'ProbeWindow.cs'
            [IO.File]::WriteAllText($probeCs, @'
using System;
using System.Runtime.InteropServices;
public static class ProbeWindow
{
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private static int s_exitCode;
    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static WndProc s_proc;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);

    public static int Run(string readyFile, int closeExitCode)
    {
        s_exitCode = closeExitCode;
        s_proc = (hwnd, msg, wParam, lParam) =>
        {
            if (msg == WM_CLOSE) { DestroyWindow(hwnd); return IntPtr.Zero; }
            if (msg == WM_DESTROY) { PostQuitMessage(s_exitCode); return IntPtr.Zero; }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        };
        string cls = "UindosillSmokeProbe_" + Guid.NewGuid().ToString("N");
        var wc = new WNDCLASS { lpfnWndProc = s_proc, lpszClassName = cls };
        RegisterClassW(ref wc);
        IntPtr hwnd = CreateWindowExW(0, cls, "Uindosill Smoke Probe", 0, 0, 0, 100, 100, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return 99;
        System.IO.File.WriteAllText(readyFile, hwnd.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        return s_exitCode;
    }
}
'@)
            $helperScript = Join-Path $scratch 'wm-close-probe.ps1'
            [IO.File]::WriteAllText($helperScript, @'
param([string] $ProbeCs, [string] $ReadyFile, [int] $CloseExitCode = 0)
Add-Type -Path $ProbeCs
exit [ProbeWindow]::Run($ReadyFile, $CloseExitCode)
'@)

            foreach ($case in @(
                    @{ mode = 'direct'; code = 0; shouldFail = $false },
                    @{ mode = 'get-process'; code = 0; shouldFail = $false },
                    @{ mode = 'get-process'; code = 7; shouldFail = $true }
                )) {
                $readyFile = Join-Path $scratch ("ready-$($case.mode)-$($case.code).txt")
                $psi = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
                $psi.UseShellExecute = $false
                $psi.CreateNoWindow = $true
                foreach ($arg in @('-NoProfile', '-File', $helperScript, '-ProbeCs', $probeCs, '-ReadyFile', $readyFile, '-CloseExitCode', [string] $case.code)) {
                    $psi.ArgumentList.Add($arg)
                }
                $started = [Diagnostics.Process]::Start($psi)
                try {
                    $waitUntil = [DateTime]::UtcNow.AddSeconds(20)
                    while (-not [IO.File]::Exists($readyFile)) {
                        if ($started.HasExited) { throw "Probe child exited early ($($started.ExitCode))." }
                        if ([DateTime]::UtcNow -ge $waitUntil) { throw 'Timed out waiting for probe window.' }
                        Start-Sleep -Milliseconds 50
                    }
                    $probeHwnd = [IntPtr]::new([long] ([IO.File]::ReadAllText($readyFile).Trim()))
                    $target = if ($case.mode -eq 'get-process') { Get-Process -Id $started.Id } else { $started }
                    if ($case.shouldFail) {
                        $caughtNonZero = $false
                        try { [void] (Close-ProcessWindowCleanly -Process $target -WindowHandle $probeHwnd -TimeoutSeconds 15) }
                        catch { $caughtNonZero = ($_.Exception.Message -like "*exited with code $($case.code) on clean close*") }
                        if (-not $caughtNonZero) {
                            throw "Close-ProcessWindowCleanly did not reject non-zero exit code $($case.code) via $($case.mode)."
                        }
                    }
                    else {
                        $returnedCode = Close-ProcessWindowCleanly -Process $target -WindowHandle $probeHwnd -TimeoutSeconds 15
                        if ($returnedCode -ne 0) {
                            throw "Close-ProcessWindowCleanly returned $returnedCode via $($case.mode), expected 0."
                        }
                    }
                }
                finally {
                    # Direct mode closes and disposes $started itself, unless the probe failed before that.
                    try {
                        if (-not $started.HasExited) { $started.Kill($true); [void] $started.WaitForExit(5000) }
                    }
                    catch { }
                    finally { $started.Dispose() }
                }
            }
        }
    }
    finally {
        if ([IO.Directory]::Exists($scratch)) {
            Remove-Item -LiteralPath $scratch -Recurse -Force
        }
    }

    Write-Host 'All offline synthetic checks in scripts/check-installed-release.ps1 passed.'
}

if ($SelfCheck) {
    Invoke-SelfCheck
    return
}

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

Register-NativeWindowHelper

function Start-SmokeProcess([string] $Executable, [string[]] $Arguments, [bool] $NoWindow = $true) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $NoWindow
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    [Diagnostics.Process]::Start($start)
}

function Wait-SmokeProcess([Diagnostics.Process] $Process, [string] $Label, [int] $TimeoutSeconds) {
    try {
        if (-not $Process.WaitForExit($TimeoutSeconds * 1000)) {
            $Process.Kill($true)
            [void] $Process.WaitForExit(30000)
            throw "$Label did not exit within $TimeoutSeconds seconds."
        }
        if ($Process.ExitCode -ne 0) { throw "$Label exited $($Process.ExitCode)." }
    }
    finally { $Process.Dispose() }
}

function Invoke-SmokeProcess([string] $Executable, [string[]] $Arguments, [int] $TimeoutSeconds) {
    $process = Start-SmokeProcess $Executable $Arguments $true
    Wait-SmokeProcess $process $Executable $TimeoutSeconds
}

function Test-AppMutexPresent {
    $mutex = $null
    try {
        if ([Threading.Mutex]::TryOpenExisting('Local\UindosillDesktopApplication', [ref] $mutex)) {
            $mutex.Dispose()
            return $true
        }
        return $false
    }
    catch [UnauthorizedAccessException] {
        return $true
    }
    catch [IO.IOException] {
        return $false
    }
}

function Get-InstalledAppProcesses([string] $ExecutablePath, [int[]] $ExcludePids = @()) {
    $expectedPath = [IO.Path]::GetFullPath($ExecutablePath)
    $results = [Collections.Generic.List[Diagnostics.Process]]::new()
    foreach ($proc in @(Get-Process -Name 'Uindosill' -ErrorAction SilentlyContinue)) {
        if ($proc.Id -in $ExcludePids) {
            $proc.Dispose()
            continue
        }
        $matchesPath = $false
        try {
            $path = [UindosillReleaseSmoke.NativeWindow]::TryGetProcessPath($proc.Id)
            if ([string]::IsNullOrWhiteSpace($path)) {
                $path = $proc.MainModule.FileName
            }
            $matchesPath = (-not [string]::IsNullOrWhiteSpace($path)) -and
                ([IO.Path]::GetFullPath($path.Trim()) -ieq $expectedPath)
        }
        catch {
            $matchesPath = $false
        }
        if ($matchesPath) {
            try {
                # Retain a live OS process handle immediately so Process.ExitCode stays readable
                # even if the discovered process exits during startup or on WM_CLOSE.
                [void] $proc.SafeHandle
                $results.Add($proc)
            }
            catch {
                $proc.Dispose()
            }
        }
        else {
            $proc.Dispose()
        }
    }
    $results.ToArray()
}

function Stop-LingeringInstalledApp([string] $ExecutablePath) {
    foreach ($proc in Get-InstalledAppProcesses $ExecutablePath) {
        try {
            if (-not $proc.HasExited) {
                $proc.Kill($true)
                [void] $proc.WaitForExit(15000)
            }
        }
        catch {
        }
        finally {
            $proc.Dispose()
        }
    }
}

function Wait-UsableAppWindow(
    [Diagnostics.Process] $Process,
    [bool] $RequireAppMutex,
    [int] $TimeoutSeconds) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $hwnd = [IntPtr]::Zero
    $title = ''
    while ([DateTime]::UtcNow -lt $deadline) {
        $Process.Refresh()
        if ($Process.HasExited) {
            throw "Uindosill.exe (PID $($Process.Id)) exited unexpectedly during startup with code $($Process.ExitCode)."
        }
        $mutexReady = (-not $RequireAppMutex) -or (Test-AppMutexPresent)
        $candidateTitle = ''
        $candidateHwnd = [UindosillReleaseSmoke.NativeWindow]::FindVisibleWindow($Process.Id, [ref] $candidateTitle)
        if ($mutexReady -and $candidateHwnd -ne [IntPtr]::Zero -and
            [UindosillReleaseSmoke.NativeWindow]::IsResponsive($candidateHwnd, 5000)) {
            $hwnd = $candidateHwnd
            $title = $candidateTitle
            break
        }
        Start-Sleep -Milliseconds 200
    }
    if ($hwnd -eq [IntPtr]::Zero) {
        throw "Uindosill.exe (PID $($Process.Id)) did not present a responsive main window within $TimeoutSeconds seconds (appMutex=$(Test-AppMutexPresent))."
    }

    # Allow OnOpened handlers to settle and confirm the window remains alive and responsive.
    Start-Sleep -Seconds 1
    $Process.Refresh()
    if ($Process.HasExited) {
        throw "Uindosill.exe (PID $($Process.Id)) crashed right after opening with code $($Process.ExitCode)."
    }
    if (-not [UindosillReleaseSmoke.NativeWindow]::IsResponsive($hwnd, 5000)) {
        throw "Uindosill.exe (PID $($Process.Id)) stopped responding after opening."
    }

    [ordered]@{
        hwnd  = $hwnd
        title = $title
    }
}

function Wait-ReopenedApp([string] $ExecutablePath, [int[]] $ExcludePids, [int] $TimeoutSeconds) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $found = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        $running = @(Get-InstalledAppProcesses $ExecutablePath $ExcludePids)
        if ($running.Count -gt 0) {
            $found = $running[0]
            [void] $found.SafeHandle
            for ($i = 1; $i -lt $running.Count; $i++) { $running[$i].Dispose() }
            break
        }
        Start-Sleep -Milliseconds 200
    }
    if ($null -eq $found) {
        throw "Upgrade with /RESTARTAPP did not reopen $ExecutablePath within $TimeoutSeconds seconds."
    }
    $found
}

function Close-AppCleanly([Diagnostics.Process] $Process, [IntPtr] $WindowHandle, [string] $ExecutablePath, [int] $TimeoutSeconds) {
    $exitCode = Close-ProcessWindowCleanly -Process $Process -WindowHandle $WindowHandle -TimeoutSeconds $TimeoutSeconds

    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        $remaining = @(Get-InstalledAppProcesses $ExecutablePath)
        $count = $remaining.Count
        foreach ($p in $remaining) { $p.Dispose() }
        if ($count -eq 0 -and -not (Test-AppMutexPresent)) {
            return $exitCode
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Uindosill.exe or Local\UindosillDesktopApplication mutex remained active after closing."
}

function Get-RegisteredUninstaller([string] $ExpectedVersion = $Version) {
    $registration = Get-ItemProperty -LiteralPath $userKey
    if ($registration.DisplayVersion -cne $ExpectedVersion -or
        $registration.InstallLocation.TrimEnd('\') -ne $installRoot -or
        (Test-Path -LiteralPath $machineKey)) {
        throw "The per-user Add or Remove Programs entry has the wrong version ($($registration.DisplayVersion) vs $ExpectedVersion), location or scope."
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
    Invoke-SmokeProcess $Uninstaller ($silent + "/LOG=$Log") 180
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
                location  = $key.GetValue('InstallLocation')
                uninstall = $key.GetValue('UninstallString')
            }
        }
        finally { $key.Dispose() }
    }
}

function Assert-PristineInstallState([string] $Context) {
    foreach ($path in @($installRoot, $userKey, $machineKey) + $shortcuts) {
        if (Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue) {
            throw "$Context needs a clean install state. This path already exists: $path"
        }
    }
    $running = @(Get-InstalledAppProcesses (Join-Path $installRoot 'Uindosill.exe'))
    try {
        if ($running.Count -gt 0 -or (Test-AppMutexPresent)) {
            throw "$Context needs no running installed Uindosill.exe instance."
        }
    }
    finally {
        foreach ($p in $running) { $p.Dispose() }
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

$isGitHubHostedRunner = Test-GitHubHostedRunner $env:GITHUB_ACTIONS $env:RUNNER_ENVIRONMENT
$runMigration = $isGitHubHostedRunner -and (-not $SkipMigration)

$outputPath = Get-FullPath $Output
$evidenceRoot = [IO.Path]::GetDirectoryName($outputPath)
[void] [IO.Directory]::CreateDirectory($evidenceRoot)
$silent = '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
$report = [ordered]@{
    version      = $Version
    commit       = $Commit
    installs     = @()
    migrationRan = $runMigration
    migrations   = @()
    passed       = $false
}
$sentinel = Join-Path $userDataRoot 'installer-smoke-keep.txt'
$sentinelText = 'Installer checks must preserve user data.'
$retiredModelText = 'Retired Parakeet speech weights sentinel preserved across upgrade and silent uninstall.'
$previousDataRoot = $env:UINDOSILL_USER_DATA_DIR
$uninstaller = $null
$createdUserDataRoot = $false
$downloadScratchDirs = [Collections.Generic.List[string]]::new()
$plantedUserDataFiles = [Collections.Generic.List[string]]::new()
$plantedUserDataSubdirs = [Collections.Generic.List[string]]::new()
$appExe = Join-Path $installRoot 'Uindosill.exe'

try {
    New-Item -ItemType Directory -Path $userDataRoot | Out-Null
    $createdUserDataRoot = $true
    [IO.File]::WriteAllText($sentinel, $sentinelText)
    $plantedUserDataFiles.Add($sentinel)
    $env:UINDOSILL_USER_DATA_DIR = $userDataRoot

    # ---- Part 1: Newly built win -> win-cuda -> win smoke and silent uninstall ----
    foreach ($step in 'install-win', 'replace-win-cuda', 'replace-win') {
        $channel = $step.Substring($step.IndexOf('-') + 1)
        $installer = Join-Path $releaseRoot "UindosillDesktop-$channel-Setup.exe"
        $installLog = Join-Path $evidenceRoot "installer-smoke-$step.log"
        Invoke-SmokeProcess $installer ($silent + '/SP-' + "/LOG=$installLog") 360
        $uninstaller = Get-RegisteredUninstaller $Version

        $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($appExe)
        if (($versionInfo.ProductVersion -split '\+')[0] -cne $Version) {
            throw "Installed application reports $($versionInfo.ProductVersion), expected $Version."
        }
        $channelMarker = (Get-Content -Raw -LiteralPath (Join-Path $installRoot 'install-channel.txt')).Trim()
        if ($channelMarker -cne $channel) { throw "Installed channel is '$channelMarker', expected '$channel'." }
        foreach ($shortcut in $shortcuts) {
            if (-not [IO.File]::Exists($shortcut)) { throw "Install did not create $shortcut." }
        }

        $expected = $payload.channels[$channel]
        Assert-CleanInstallArtifacts -InstallRoot $installRoot -Channel $channel -ExpectedFiles $expected -ForbidParakeetBinary
        if ([IO.File]::ReadAllText($sentinel) -cne $sentinelText) { throw 'Setup changed the user-data sentinel.' }
        $report.installs += [ordered]@{
            step           = $step
            channel        = $channel
            location       = $installRoot
            productVersion = $versionInfo.ProductVersion
            verifiedFiles  = $expected.Count
        }
        Write-Host "$step matched its publish and preserved user data."
    }
    Remove-SmokeInstall $uninstaller (Join-Path $evidenceRoot 'installer-smoke-uninstall.log')
    $uninstaller = $null
    if ([IO.File]::ReadAllText($sentinel) -cne $sentinelText) { throw 'Uninstall changed the user-data sentinel.' }
    Write-Host 'Silent uninstall removed the program and preserved user data.'

    # ---- Part 2: Hosted-only public v1.0.3 -> new release in-place migration acceptance ----
    if ($runMigration) {
        foreach ($channel in $channels) {
            Assert-PristineInstallState "v$baselineVersion -> $Version migration ($channel)"
            Assert-DiskSpace $appData 4GB "v$baselineVersion -> $Version $channel install root"

            $pin = $baselinePins[$channel]
            $scratchBase = Select-DownloadScratchRoot ([long] $pin.bytes)
            $downloadScratchDir = Join-Path $scratchBase ('uindosill-baseline-' + $channel + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
            $downloadScratchDirs.Add($downloadScratchDir)
            $baselineInstaller = Join-Path $downloadScratchDir $pin.fileName
            $fixture = Initialize-MigrationUserData -DataRoot $userDataRoot -SentinelText $sentinelText -RetiredModelText $retiredModelText
            foreach ($knownFile in $fixture.sentinelPath, $fixture.settingsPath, $fixture.retiredModelPath) {
                if (-not $plantedUserDataFiles.Contains($knownFile)) { $plantedUserDataFiles.Add($knownFile) }
            }
            if (-not $plantedUserDataSubdirs.Contains($fixture.modelsDir)) { $plantedUserDataSubdirs.Add($fixture.modelsDir) }

            Write-Host "Starting v$baselineVersion -> $Version in-place migration acceptance for channel '$channel'..."
            try {
                Get-PinnedInstaller -Pin $pin -Destination $baselineInstaller
                $baselineLog = Join-Path $evidenceRoot "installer-smoke-migrate-$channel-baseline.log"
                Invoke-SmokeProcess $baselineInstaller ($silent + '/SP-' + "/LOG=$baselineLog") 360
                $uninstaller = Get-RegisteredUninstaller $baselineVersion
            }
            finally {
                # Delete each large baseline download right after install to preserve runner disk space.
                # A file that is still in use here gets a second attempt when the run ends.
                if ([IO.Directory]::Exists($downloadScratchDir)) {
                    Remove-Item -LiteralPath $downloadScratchDir -Recurse -Force -ErrorAction SilentlyContinue
                }
            }

            $baselineVersionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($appExe)
            if (($baselineVersionInfo.ProductVersion -split '\+')[0] -cne $baselineVersion) {
                throw "Baseline $channel install reports $($baselineVersionInfo.ProductVersion), expected $baselineVersion."
            }
            $baselineChannel = (Get-Content -Raw -LiteralPath (Join-Path $installRoot 'install-channel.txt')).Trim()
            if ($baselineChannel -cne $channel) {
                throw "Baseline installed channel is '$baselineChannel', expected '$channel'."
            }
            $baselineParakeetFiles = @(Get-ChildItem -LiteralPath $installRoot -Recurse -File -Force -Filter 'parakeet.dll')
            if ($baselineParakeetFiles.Count -eq 0) {
                throw "Baseline v$baselineVersion ($channel) install did not contain expected parakeet.dll payload."
            }
            if (Test-Path -LiteralPath (Join-Path $installRoot 'install-files.pending')) {
                throw "Baseline v$baselineVersion ($channel) left install-files.pending behind."
            }
            Assert-MigrationUserDataIntact -Fixture $fixture -SentinelText $sentinelText -Phase "v$baselineVersion ($channel) baseline install"

            # Exercise the exact v1.0.3 in-app update handoff: v1.0.3 running -> launches new Setup
            # with /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTAPP /DIR=<installRoot> (no /LOG;
            # Setup writes its own auto-log to TEMP) -> old app exits cleanly -> new Setup upgrades
            # in place and reopens the new Uindosill.exe UI from the exact install path.
            $oldApp = Start-SmokeProcess $appExe @() $false
            $oldPid = $oldApp.Id
            try {
                $oldWindow = Wait-UsableAppWindow -Process $oldApp -RequireAppMutex $false -TimeoutSeconds 45
            }
            catch {
                try {
                    if (-not $oldApp.HasExited) { $oldApp.Kill($true); [void] $oldApp.WaitForExit(15000) }
                }
                catch { }
                finally { $oldApp.Dispose() }
                throw
            }
            Write-Host "Baseline v$baselineVersion ($channel) opened window '$($oldWindow.title)' (PID $oldPid); starting live upgrade handoff."

            $newInstaller = Join-Path $releaseRoot "UindosillDesktop-$channel-Setup.exe"
            $upgradeLogCopy = Join-Path $evidenceRoot "installer-smoke-migrate-$channel-upgrade.log"
            $tempLogRoot = [IO.Path]::GetTempPath()
            $existingTempLogs = @(
                Get-ChildItem -LiteralPath $tempLogRoot -File -Filter 'Setup Log *.txt' -ErrorAction SilentlyContinue |
                    ForEach-Object FullName
            )
            $upgradeStartedUtc = [DateTime]::UtcNow.AddSeconds(-2)
            $upgradeArgs = @(
                '/VERYSILENT',
                '/SUPPRESSMSGBOXES',
                '/NORESTART',
                '/RESTARTAPP',
                "/DIR=$installRoot"
            )
            $upgradeProcess = Start-SmokeProcess $newInstaller $upgradeArgs $false
            $upgradeWaited = $false
            $capturedAutoLog = $null
            try {
                [void] (Close-AppCleanly -Process $oldApp -WindowHandle $oldWindow.hwnd -ExecutablePath $appExe -TimeoutSeconds 30)
                $upgradeWaited = $true
                Wait-SmokeProcess $upgradeProcess "upgrade $channel ($newInstaller)" 420
            }
            catch {
                if (-not $upgradeWaited) {
                    try {
                        if (-not $upgradeProcess.HasExited) {
                            $upgradeProcess.Kill($true)
                            [void] $upgradeProcess.WaitForExit(15000)
                        }
                    }
                    catch { }
                    finally { $upgradeProcess.Dispose() }
                }
                Stop-LingeringInstalledApp $appExe
                throw
            }
            finally {
                try {
                    $capturedAutoLog = Copy-LatestSetupAutoLog -TempDirectory $tempLogRoot -PreviousLogs $existingTempLogs -StartedUtc $upgradeStartedUtc -Destination $upgradeLogCopy
                }
                catch {
                    Write-Warning "Could not copy Setup TEMP auto-log for $channel upgrade: $($_.Exception.Message)"
                }
            }
            if (-not $capturedAutoLog) {
                throw "Upgrade $channel did not produce an automatic Inno Setup log in $tempLogRoot."
            }

            $reopened = Wait-ReopenedApp -ExecutablePath $appExe -ExcludePids @($oldPid) -TimeoutSeconds 45
            $reopenedPid = $reopened.Id
            $reopenedClosed = $false
            try {
                $reopenedWindow = Wait-UsableAppWindow -Process $reopened -RequireAppMutex $true -TimeoutSeconds 45
                $reopenedPath = [UindosillReleaseSmoke.NativeWindow]::TryGetProcessPath($reopenedPid)
                if ([string]::IsNullOrWhiteSpace($reopenedPath) -or
                    ([IO.Path]::GetFullPath($reopenedPath) -ine [IO.Path]::GetFullPath($appExe))) {
                    throw "Reopened Uindosill.exe path '$reopenedPath' does not match expected '$appExe'."
                }
                $reopenedProductVersion = ([Diagnostics.FileVersionInfo]::GetVersionInfo($reopenedPath).ProductVersion -split '\+')[0]
                if ($reopenedProductVersion -cne $Version) {
                    throw "Reopened Uindosill.exe (PID $reopenedPid) reports version '$reopenedProductVersion', expected '$Version'."
                }
                $reopenedClosed = $true
                $reopenedExitCode = Close-AppCleanly -Process $reopened -WindowHandle $reopenedWindow.hwnd -ExecutablePath $appExe -TimeoutSeconds 30
            }
            catch {
                if (-not $reopenedClosed) {
                    try { $reopened.Dispose() } catch { }
                }
                throw
            }
            Write-Host "Upgraded $Version ($channel) reopened '$($reopenedWindow.title)' at '$reopenedPath' (PID $reopenedPid) and exited cleanly ($reopenedExitCode)."

            # Verify upgraded registration, version, channel, shortcuts, exact payload, absent
            # staging/backup/pending/parakeet.dll, and preserved user data (including retired model).
            $uninstaller = Get-RegisteredUninstaller $Version
            $upgradedVersionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($appExe)
            if (($upgradedVersionInfo.ProductVersion -split '\+')[0] -cne $Version) {
                throw "Upgraded $channel application reports $($upgradedVersionInfo.ProductVersion), expected $Version."
            }
            $upgradedChannel = (Get-Content -Raw -LiteralPath (Join-Path $installRoot 'install-channel.txt')).Trim()
            if ($upgradedChannel -cne $channel) {
                throw "Upgraded channel is '$upgradedChannel', expected '$channel'."
            }
            foreach ($shortcut in $shortcuts) {
                if (-not [IO.File]::Exists($shortcut)) { throw "Upgraded $channel install is missing $shortcut." }
            }

            $expected = $payload.channels[$channel]
            Assert-CleanInstallArtifacts -InstallRoot $installRoot -Channel $channel -ExpectedFiles $expected -ForbidParakeetBinary
            Assert-MigrationUserDataIntact -Fixture $fixture -SentinelText $sentinelText -Phase "v$baselineVersion -> $Version ($channel) upgrade"

            # Silent uninstall after upgrade must remove program/registration and preserve user data.
            Remove-SmokeInstall $uninstaller (Join-Path $evidenceRoot "installer-smoke-migrate-$channel-uninstall.log")
            $uninstaller = $null
            Assert-MigrationUserDataIntact -Fixture $fixture -SentinelText $sentinelText -Phase "v$baselineVersion -> $Version ($channel) uninstall"
            Remove-SmokeUserDataFiles -DataRoot $userDataRoot `
                -KnownFiles @($fixture.sentinelPath, $fixture.settingsPath, $fixture.retiredModelPath) `
                -KnownSubdirs @($fixture.modelsDir)

            $report.migrations += [ordered]@{
                baselineVersion         = $baselineVersion
                channel                 = $channel
                baselineInstallerBytes  = $pin.bytes
                baselineInstallerSha256 = $pin.sha256
                baselineParakeetFiles   = $baselineParakeetFiles.Count
                productVersion          = $upgradedVersionInfo.ProductVersion
                verifiedFiles           = $expected.Count
                reopenedPid             = $reopenedPid
                reopenedExecutable      = $reopenedPath
                reopenedWindowTitle     = $reopenedWindow.title
                reopenedExitCode        = $reopenedExitCode
                upgradeAutoLogSource    = [IO.Path]::GetFileName($capturedAutoLog)
                userDataPreserved       = $true
                retiredModelPreserved   = $true
                uninstalled             = $true
            }
            Write-Host "v$baselineVersion -> $Version migration acceptance passed for '$channel' ($($expected.Count) files verified)."
        }
    }
    elseif ($SkipMigration) {
        Write-Host 'Skipping v1.0.3 migration downloads because of -SkipMigration.'
    }
    else {
        Write-Host 'Skipping hosted-only v1.0.3 migration downloads on local/non-hosted run.'
    }

    $legacyAfter = Get-LegacyRegistration
    if (($legacyRegistration | ConvertTo-Json -Compress) -cne ($legacyAfter | ConvertTo-Json -Compress)) {
        throw 'The install cycle changed the legacy Add or Remove Programs registration.'
    }
    $report['userDataPreserved'] = $true
    $report.passed = $true
}
catch {
    $report['error'] = $_.Exception.Message
    Stop-LingeringInstalledApp $appExe
    # The clean-profile check preceded setup. Remove only the smoke install registered here.
    if ($uninstaller -and [IO.File]::Exists($uninstaller)) {
        try { Remove-SmokeInstall $uninstaller (Join-Path $evidenceRoot 'installer-smoke-cleanup.log') }
        catch { Write-Warning "Smoke cleanup could not uninstall $installRoot. $($_.Exception.Message)" }
    }
    throw
}
finally {
    Stop-LingeringInstalledApp $appExe
    foreach ($directory in $downloadScratchDirs) {
        if ([IO.Directory]::Exists($directory)) {
            Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    $env:UINDOSILL_USER_DATA_DIR = $previousDataRoot
    try {
        if ($createdUserDataRoot) {
            # Never recursively delete %LOCALAPPDATA%\Uindosill; remove only files we planted and
            # delete the directory only if it is completely empty.
            Remove-SmokeUserDataFiles -DataRoot $userDataRoot `
                -KnownFiles $plantedUserDataFiles.ToArray() `
                -KnownSubdirs $plantedUserDataSubdirs.ToArray()
        }
    }
    catch {
        $report.passed = $false
        $report['cleanupError'] = $_.Exception.Message
        throw
    }
    finally {
        $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $outputPath -Encoding utf8
    }
}
