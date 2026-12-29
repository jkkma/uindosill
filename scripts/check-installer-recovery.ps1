<#
.SYNOPSIS
    Check that build/uindosill.iss installs, updates, recovers and uninstalls safely.
.DESCRIPTION
    Compiles the real installer script with small stand-in payloads and runs it in a scratch folder.
    The IsolatedRoot define moves every folder it uses there, and leaves out the shortcuts and the
    Windows registration, so nothing here touches an installed copy, user data or the registry.

    Four groups run side by side, each with its own application ID and folder:
      upgrade   clean installs, updates, downgrades, channel switches and uninstalls
      blocked   files in use, a running copy, and a swap that Windows refuses part-way
      recovery  interrupted installs, damaged inventories, low disk space and failed in-app updates
      foreign   files, links and folders that do not belong to the application

    scripts/check-installed-release.ps1 covers the real packages and the Windows registration.
.EXAMPLE
    ./scripts/check-installer-recovery.ps1 -InnoSetupCompiler (./scripts/stage-inno-setup.ps1)
#>
[CmdletBinding(DefaultParameterSetName = 'All')]
param(
    [Parameter(Mandatory, ParameterSetName = 'All')]
    [string] $InnoSetupCompiler,

    # Keeps the scratch folder, including every Setup log.
    [Parameter(ParameterSetName = 'All')]
    [switch] $KeepFiles,

    # Used by the script to run one group.
    [Parameter(Mandatory, ParameterSetName = 'Group', DontShow)]
    [ValidateSet('upgrade', 'blocked', 'recovery', 'foreign')]
    [string] $Group,

    [Parameter(Mandatory, ParameterSetName = 'Group', DontShow)]
    [string] $Scratch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The installer check requires Windows.' }

# The installers each group needs. Setup and uninstall wait this long for files in use.
$groups = [ordered]@{
    upgrade  = 'old', 'new', 'cuda', 'wizard'
    blocked  = 'old', 'new', 'cuda'
    recovery = 'old', 'new', 'large'
    foreign  = 'old', 'new'
}
$busyWaitSeconds = 3

if (-not ('UindosillInstallerCheck.Windows' -as [type])) {
    Add-Type -Namespace UindosillInstallerCheck -Name Windows -MemberDefinition @'
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string type, string caption);
[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr first, IntPtr second);
[DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
'@
}

if ($PSCmdlet.ParameterSetName -eq 'All') {
    $repo = Split-Path -Parent $PSScriptRoot
    $compiler = (Resolve-Path -LiteralPath $InnoSetupCompiler).Path
    $uninstallKey = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall'
    $registered = @(Get-ChildItem -LiteralPath $uninstallKey -ErrorAction SilentlyContinue | ForEach-Object PSChildName)
    $root = Join-Path ([IO.Path]::GetTempPath()) ('uindosill-installer-check-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
    [void] [IO.Directory]::CreateDirectory($root)
    $passed = $false
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        # A stand-in program that records each launch, and can stay open to hold its own file.
        $source = Join-Path $root 'stub.cs'
        [IO.File]::WriteAllText($source, @'
using System.IO;
using System.Threading;
static class Stub
{
    static int Main(string[] args)
    {
        var folder = Path.GetDirectoryName(typeof(Stub).Assembly.Location);
        while (!File.Exists(Path.Combine(folder, "launches.txt"))) folder = Path.GetDirectoryName(folder);
        File.AppendAllText(Path.Combine(folder, "launches.txt"), "launched " + string.Join(" ", args) + "\n");
        if (args.Length > 0 && args[0] == "--hold") Thread.Sleep(120000);
        return 0;
    }
}
'@)
        $stub = Join-Path $root 'stub.exe'
        $csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        & $csc /nologo /target:winexe "/out:$stub" $source
        if ($LASTEXITCODE -ne 0) { throw 'Could not compile the stand-in program.' }
        $stubBytes = [IO.File]::ReadAllBytes($stub)

        # `old` has the shape of a release with files that `new` no longer ships. `zz/last.dll` sorts
        # after the others, so a swap that fails on it has already moved them.
        $shared = 'asr/transcribe.dll', 'tools/helper.exe', 'zz/last.dll', 'readme.txt'
        $payloads = @{
            old   = @{ version = '1.0.3'; channel = 'win'; files = $shared + 'parakeet.dll', 'native/vulkan/gone.dll' }
            new   = @{ version = '1.1.0'; channel = 'win'; files = $shared + 'asr/cohere.dll' }
            cuda  = @{ version = '1.1.0'; channel = 'win-cuda'; files = $shared + 'asr/cohere.dll', 'native/cuda/ggml-cuda.dll' }
            large = @{ version = '1.1.0'; channel = 'win'; files = $shared + 'asr/cohere.dll' }
            wizard = @{ version = '1.1.0'; channel = 'win'; files = $shared + 'asr/cohere.dll' }
        }
        foreach ($name in $payloads.Keys) {
            $payload = $payloads[$name]
            $publish = Join-Path $root "payload/$name"
            foreach ($file in @('Uindosill.exe') + $payload.files) {
                $path = Join-Path $publish $file
                [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                $tag = [Text.Encoding]::ASCII.GetBytes("$file $($payload.version)")
                [IO.File]::WriteAllBytes($path, ([IO.Path]::GetExtension($file) -eq '.exe' ? $stubBytes + $tag : $tag))
            }
            Set-Content -LiteralPath (Join-Path $publish 'install-channel.txt') -Value $payload.channel -Encoding ascii
            @('Uindosill.exe') + $payload.files + 'install-channel.txt', 'install-files.txt' |
                ForEach-Object { $_.Replace('/', '\') } | Sort-Object |
                Set-Content -LiteralPath (Join-Path $publish 'install-files.txt') -Encoding utf8
        }

        # Interactive Setup needs someone to press its buttons. This includes the installer script unchanged
        # and presses the wizard's own button, once per page and only while the wizard offers it. Doing it
        # from inside Setup needs no visible desktop and cannot press a page twice.
        $installerScript = Join-Path $repo 'build/uindosill.iss'
        $wizardScript = Join-Path $root 'wizard.iss'
        [IO.File]::WriteAllText($wizardScript, "#include `"$installerScript`"`n" + @'

[Code]
var
  PressTimer, PressedPage: Integer;
  Pressing: Boolean;

function SetTimer(Window, Event, Elapse, Callback: Longword): Longword;
  external 'SetTimer@user32.dll stdcall';
function KillTimer(Window, Event: Longword): Boolean;
  external 'KillTimer@user32.dll stdcall';

procedure PressButton(Window, Message, Event, Time: Longword);
var
  Button: TNewButton;
begin
  Button := WizardForm.NextButton;
  if Pressing or (WizardForm.CurPageID = PressedPage) or not Button.Visible or not Button.Enabled then
    exit;
  Pressing := True;
  PressedPage := WizardForm.CurPageID;
  if PressedPage = wpFinished then
    KillTimer(0, PressTimer);
  Log('Wizard button: ' + Button.Caption);
  Button.OnClick(Button);
  Pressing := False;
end;

procedure InitializeWizard;
begin
  PressTimer := SetTimer(0, 0, 100, CreateCallback(@PressButton));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  Log('Wizard page: ' + IntToStr(CurPageID));
end;
'@)

        # One at a time: compilers that start together can fail with an I/O error.
        $icon = Join-Path $repo 'brand/uindosill.ico'
        $count = 0
        foreach ($name in $groups.Keys) {
            foreach ($payload in $groups[$name]) {
                $id = "UindosillInstallerCheck$name"
                $version = $payloads[$payload].version
                $needed = $payload -eq 'large' ? 1125899906842624 : 1000000
                $output = & $compiler /Qp "/O$root\$name\setup" "/F$payload" `
                    "/DPackageId=$id" "/DPackageTitle=$id" '/DMainExe=Uindosill.exe' `
                    "/DProductVersion=$version" "/DNumericVersion=$version.0" "/DBrandIcon=$icon" `
                    "/DPublishDir=$root\payload\$payload" "/DAppMutexName=Local\${id}Application" `
                    "/DPayloadBytes=$needed" "/DBusyWaitSeconds=$busyWaitSeconds" `
                    "/DIsolatedRoot=$root\$name" ($payload -eq 'wizard' ? $wizardScript : $installerScript) 2>&1
                if ($LASTEXITCODE -ne 0) { throw "Could not compile $name/${payload}:`n$($output -join "`n")" }
                $count++
            }
        }
        Write-Host ("Compiled {0} installers in {1:N0} s." -f $count, $clock.Elapsed.TotalSeconds)

        $script = $PSCommandPath
        $results = @($groups.Keys | ForEach-Object -ThrottleLimit 4 -Parallel {
                & $using:script -Group $_ -Scratch $using:root
            })
        $expected = 0
        foreach ($result in $results) {
            Write-Host ("  {0}  {1,-9} {2} ({3:N1} s)" -f ($result.error ? 'FAIL' : 'pass'), $result.group, $result.name, $result.seconds)
            if ($result.error) {
                Write-Host "        $($result.error)"
                foreach ($line in $result.log) { Write-Host "        | $line" }
            }
        }
        $failed = @($results | Where-Object error)
        $after = @(Get-ChildItem -LiteralPath $uninstallKey -ErrorAction SilentlyContinue | ForEach-Object PSChildName)
        $added = @($after | Where-Object { $_ -notin $registered -and $_ -like 'UindosillInstallerCheck*' })
        if ($added) { throw "The isolated installer registered itself with Windows: $($added -join ', ')." }
        if (@($results | ForEach-Object group | Sort-Object -Unique).Count -ne $groups.Count) { throw 'A group reported no cases.' }
        if ($failed) { throw "$($failed.Count) of $($results.Count) installer cases failed." }
        $passed = $true
        Write-Host ("All {0} installer cases passed in {1:N0} s." -f $results.Count, $clock.Elapsed.TotalSeconds)
    }
    finally {
        if ($KeepFiles -or -not $passed) { Write-Host "Setup logs: $root" }
        else { Remove-Item -LiteralPath $root -Recurse -Force }
    }
    return
}

# ---- One group ----

$home_ = Join-Path $Scratch $Group
$app = Join-Path $home_ 'app'
$temp = Join-Path $home_ 'temp'
$outside = Join-Path $home_ 'outside'
$launches = Join-Path $home_ 'launches.txt'
$id = "UindosillInstallerCheck$Group"
$staging = Join-Path $app 'install-staging'
$backup = Join-Path $app 'install-backup'
$pending = Join-Path $app 'install-files.pending'
$silent = '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
$script:run = 0
$script:lastLog = $null
$script:started = @()

function Start-Program([string] $Path, [string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($Path)
    $start.UseShellExecute = $false
    # Setup's own log and temporary files stay in the scratch folder.
    $start.Environment['TEMP'] = $temp
    $start.Environment['TMP'] = $temp
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $script:started += $process.Id
    $process
}

function Wait-Program([Diagnostics.Process] $Process, [int] $Seconds = 60) {
    try {
        if (-not $Process.WaitForExit($Seconds * 1000)) {
            $Process.Kill($true)
            throw "$($Process.StartInfo.FileName) did not exit within $Seconds seconds. Log: $script:lastLog"
        }
        $Process.ExitCode
    }
    finally { $Process.Dispose() }
}

function Wait-Until([string] $What, [scriptblock] $Condition, [int] $Seconds = 20) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (-not (& $Condition)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out waiting for $What. Log: $script:lastLog" }
        Start-Sleep -Milliseconds 50
    }
}

function New-Log([string] $Name) {
    $script:run++
    $script:lastLog = Join-Path $home_ ('{0:d2}-{1}.log' -f $script:run, $Name)
    "/LOG=$script:lastLog"
}

function Start-Setup([string] $Payload, [string[]] $Extra = @()) {
    Start-Program (Join-Path $home_ "setup/$Payload.exe") ($silent + (New-Log $Payload) + $Extra)
}

function Invoke-Setup([string] $Payload, [string[]] $Extra = @()) { Wait-Program (Start-Setup $Payload $Extra) }

function Start-Uninstall([string[]] $Switches = $silent) {
    Start-Program (Join-Path $app 'unins000.exe') ($Switches + (New-Log 'uninstall'))
}

function Invoke-Uninstall {
    $code = Wait-Program (Start-Uninstall)
    # Inno Setup finishes from a temporary copy, so that it can remove its own program. That copy still has
    # work to do once the program has exited and gone. Closing the log is the last thing it does.
    Wait-Until 'the uninstaller to finish' { (Get-Content -LiteralPath $script:lastLog -Tail 1) -like '*Log closed.' }
    if ($code -eq 0) { Wait-Until 'the uninstaller to remove itself' { -not (Test-Path (Join-Path $app 'unins000.exe')) } }
    $code
}

function Read-Log { [IO.File]::ReadAllText($script:lastLog) }

# 6 is Yes. A box with only an OK button gives that button the ID of Cancel, 2.
function Close-Dialog([string] $Caption, [int] $Button) {
    $script:window = [IntPtr]::Zero
    Wait-Until "the window '$Caption'" {
        $script:window = [UindosillInstallerCheck.Windows]::FindWindow('#32770', $Caption)
        $script:window -ne [IntPtr]::Zero
    }
    # WM_COMMAND is what Windows sends when that button is pressed. A window that is still opening can
    # miss it.
    Wait-Until "the window '$Caption' to close" {
        [void] [UindosillInstallerCheck.Windows]::PostMessage($script:window, 0x111, [IntPtr] $Button, [IntPtr]::Zero)
        Start-Sleep -Milliseconds 100
        -not [UindosillInstallerCheck.Windows]::IsWindow($script:window)
    }
}

function Assert([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "$Message Log: $script:lastLog" }
}

function Assert-Code([int] $Code, [int[]] $Expected) {
    Assert ($Code -in $Expected) "Exit code $Code, expected $($Expected -join ' or ')."
}

function Get-Tree([string] $Root) {
    $tree = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -File -Force) {
        $tree[[IO.Path]::GetRelativePath($Root, $file.FullName).Replace('\', '/')] = (Get-FileHash -LiteralPath $file.FullName).Hash
    }
    $tree
}

# The installation must hold exactly this payload, the uninstaller, and the extra files named here.
function Assert-Installed([string] $Payload, [string[]] $Extra = @()) {
    $expected = Get-Tree (Join-Path $Scratch "payload/$Payload")
    $actual = Get-Tree $app
    foreach ($file in $expected.Keys) {
        Assert $actual.ContainsKey($file) "$file is missing from the $Payload installation."
        Assert ($actual[$file] -eq $expected[$file]) "$file differs from the $Payload payload."
    }
    foreach ($file in $Extra + 'unins000.exe', 'unins000.dat') { Assert $actual.ContainsKey($file) "$file is missing." }
    $unexpected = @($actual.Keys | Where-Object { -not $expected.ContainsKey($_) -and $_ -notin $Extra + 'unins000.exe', 'unins000.dat' })
    Assert (-not $unexpected) "Unexpected files after installing ${Payload}: $($unexpected -join ', ')."
    foreach ($folder in Get-ChildItem -LiteralPath $app -Recurse -Directory -Force) {
        Assert (($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            [IO.Directory]::GetFileSystemEntries($folder.FullName).Length) "An empty folder was left behind: $($folder.FullName)."
    }
}

function Assert-Removed([string[]] $Extra = @()) {
    if (-not $Extra) {
        Wait-Until 'the installation folder to go' { -not (Test-Path -LiteralPath $app) }
        return
    }
    $left = @((Get-Tree $app).Keys | Sort-Object)
    Assert (($left -join ',') -eq (($Extra | Sort-Object) -join ',')) "Uninstall left $($left -join ', '), expected $($Extra -join ', ')."
}

function Write-Text([string] $Path, [string] $Text = 'Not part of the application.') {
    [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Text)
}

function Lock-File([string] $Relative) {
    [IO.File]::Open((Join-Path $app $Relative), 'Open', 'Read', 'Read')
}

function Start-Helper {
    $before = [IO.File]::ReadAllText($launches)
    $helper = Start-Program (Join-Path $app 'tools/helper.exe') '--hold'
    Wait-Until 'the helper to start' { [IO.File]::ReadAllText($launches) -ne $before }
    $helper
}

function Stop-Helper([Diagnostics.Process] $Helper) {
    $Helper.Kill()
    $Helper.WaitForExit()
    $Helper.Dispose()
}

function Hold-Mutex { [Threading.Mutex]::new($false, "Local\${id}Application") }

# Denying deletion makes Windows refuse to rename the file, without the file counting as in use.
function Set-Renamable([string] $Relative, [bool] $Allowed) {
    $path = Join-Path $app $Relative
    foreach ($entry in @{ path = $path; right = 'DE' }, @{ path = [IO.Path]::GetDirectoryName($path); right = 'DC' }) {
        if ($Allowed) { & icacls.exe $entry.path /remove:d '*S-1-1-0' | Out-Null }
        else { & icacls.exe $entry.path /deny "*S-1-1-0:($($entry.right))" | Out-Null }
        if ($LASTEXITCODE -ne 0) { throw "Could not change the permissions of $($entry.path)." }
    }
}

function Set-Denied([string] $Path, [string] $Right, [bool] $Denied) {
    if ($Denied) { & icacls.exe $Path /deny "*S-1-1-0:($Right)" | Out-Null }
    else { & icacls.exe $Path /remove:d '*S-1-1-0' | Out-Null }
    if ($LASTEXITCODE -ne 0) { throw "Could not change the permissions of $Path." }
}

# Files with the names that Setup gives its temporary files.
$lookalikes = 'is-0A1B2C3D4E.tmp', 'asr/is-0A1B2C3D4E.tmp', 'install-staging/is-0A1B2C3D4E.tmp', 'install-backup/is-0A1B2C3D4E.tmp'

# Every file here with such a name, including any that a stopped Setup left.
function Get-Temporaries { (Get-Tree $app).Keys | Where-Object { $_ -match '(^|/)is-[0-9A-Z]{10}\.tmp$' } }

# Stops Setup part-way through the swap: earlier files are replaced and the old ones are in the backup.
function Stop-SetupDuringSwap {
    Set-Renamable 'zz/last.dll' $false
    try {
        $setup = Start-Setup 'new'
        Wait-Until 'the swap to begin' { Test-Path -LiteralPath (Join-Path $backup 'asr/transcribe.dll') }
        Start-Sleep -Milliseconds 300
        $setup.Kill($true)
        $setup.WaitForExit()
        $setup.Dispose()
    }
    finally { Set-Renamable 'zz/last.dll' $true }
    Assert (Test-Path -LiteralPath $pending) 'An interrupted install must leave its pending inventory.'
}

# Stops an uninstall part-way: every file but the last is in the backup. Leaves install-backup/zz/notes.txt.
function Stop-UninstallDuringMove {
    # A backup folder that takes no new files holds up the last move.
    Write-Text (Join-Path $backup 'zz/notes.txt')
    Set-Denied (Join-Path $backup 'zz') 'WD' $true
    try {
        $uninstall = Start-Uninstall
        Wait-Until 'the removal to begin' { Test-Path -LiteralPath (Join-Path $backup 'asr/transcribe.dll') }
        Start-Sleep -Milliseconds 300
        $uninstall.Kill($true)
        $uninstall.WaitForExit()
        $uninstall.Dispose()
    }
    finally { Set-Denied (Join-Path $backup 'zz') 'WD' $false }
    Assert (Test-Path -LiteralPath $pending) 'An interrupted uninstall must leave a pending inventory.'
}

function Reset-Install([switch] $Empty) {
    foreach ($path in $app, $temp, $outside, (Join-Path $home_ 'legacy')) {
        # The uninstaller's temporary copy can still be closing when the case that ran it ends.
        for ($attempt = 1; Test-Path -LiteralPath $path; $attempt++) {
            try { Remove-Item -LiteralPath $path -Recurse -Force }
            catch {
                if ($attempt -eq 50) { throw }
                Start-Sleep -Milliseconds 200
            }
        }
    }
    [void] [IO.Directory]::CreateDirectory($temp)
    [IO.File]::WriteAllText($launches, '')
    if ($Empty) { return }
    $pristine = Join-Path $home_ 'pristine'
    if (Test-Path -LiteralPath $pristine) {
        Copy-Item -LiteralPath $pristine -Destination $app -Recurse -Force
        return
    }
    Assert-Code (Invoke-Setup 'old') 0
    Assert-Installed 'old'
    Copy-Item -LiteralPath $app -Destination $pristine -Recurse -Force
}

function Test-Case([string] $Name, [scriptblock] $Body, [switch] $Empty) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $problem = $null
    $log = @()
    try {
        Reset-Install -Empty:$Empty
        & $Body
    }
    catch {
        $problem = "$($_.Exception.Message) ($($_.InvocationInfo.ScriptLineNumber))"
        # A Setup that is still open would hold the Setup mutex and fail every case after this one.
        foreach ($process in Get-Process -Id $script:started -ErrorAction SilentlyContinue) {
            if ($process.Path -like "$home_\*") { $process.Kill($true) }
        }
        if ($script:lastLog -and (Test-Path -LiteralPath $script:lastLog)) { $log = @(Get-Content -LiteralPath $script:lastLog -Tail 15) }
    }
    $script:started = @()
    [pscustomobject]@{ group = $Group; name = $Name; error = $problem; log = $log; seconds = $watch.Elapsed.TotalSeconds }
}

switch ($Group) {
    'upgrade' {
        Test-Case 'fresh install, then a silent uninstall' -Empty {
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new'
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'update removes files the new version no longer ships, and reopens the app' {
            Assert-Code (Invoke-Setup 'new' '/RESTARTAPP', "/DIR=$app") 0
            Assert-Installed 'new'
            Wait-Until 'the app to reopen' { [IO.File]::ReadAllText($launches) -eq "launched `n" }
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'update without the restart switch leaves the app closed' {
            Assert-Code (Invoke-Setup 'new') 0
            Start-Sleep -Milliseconds 500
            Assert ([IO.File]::ReadAllText($launches) -eq '') 'Setup opened the app without being asked.'
        }
        Test-Case 'same-version repair replaces missing and damaged files' {
            Assert-Code (Invoke-Setup 'new') 0
            [IO.File]::Delete((Join-Path $app 'asr/cohere.dll'))
            Write-Text (Join-Path $app 'readme.txt') 'damaged'
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new'
        }
        Test-Case 'channel switch and return' {
            Assert-Code (Invoke-Setup 'cuda') 0
            Assert-Installed 'cuda'
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new'
        }
        Test-Case 'downgrade' {
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Code (Invoke-Setup 'old') 0
            Assert-Installed 'old'
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'interactive install offers to open the app' -Empty {
            $setup = Start-Program (Join-Path $home_ 'setup/wizard.exe') '/SP-', (New-Log 'interactive')
            Assert-Code (Wait-Program $setup) 0
            $pressed = [regex]::Matches((Read-Log), 'Wizard button: &?(\w+)').ForEach({ $_.Groups[1].Value }) -join ', '
            Assert ($pressed -eq 'Next, Install, Finish') "The wizard went through these buttons: $pressed."
            Assert-Installed 'new'
            Wait-Until 'the app to open' { [IO.File]::ReadAllText($launches) -eq "launched `n" }
        }
        Test-Case 'interactive uninstall asks the app about its data before removing it' {
            $uninstall = Start-Uninstall @()
            Close-Dialog "$id Uninstall" 6
            Wait-Until 'the app to be asked' { [IO.File]::ReadAllText($launches) -eq "launched --uninstall-data`n" }
            Wait-Until 'the installed files to go' { -not (Test-Path (Join-Path $app 'Uindosill.exe')) }
            Close-Dialog "$id Uninstall" 2
            Assert-Code (Wait-Program $uninstall) 0
            Assert-Removed
        }
    }

    'blocked' {
        foreach ($locked in 'asr/transcribe.dll', 'parakeet.dll', 'Uindosill.exe') {
            Test-Case "update with $locked in use changes nothing" {
                $file = Lock-File $locked
                try { Assert-Code (Invoke-Setup 'new') 5 } finally { $file.Dispose() }
                Assert-Installed 'old'
                Assert-Code (Invoke-Setup 'new') 0
                Assert-Installed 'new'
            }
        }
        Test-Case 'update with a bundled program running changes nothing' {
            $helper = Start-Helper
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { Stop-Helper $helper }
            Assert-Installed 'old'
        }
        Test-Case 'update waits for the app to close' {
            $running = Hold-Mutex
            try {
                $setup = Start-Setup 'new'
                Wait-Until 'Setup to unpack' { Test-Path -LiteralPath (Join-Path $staging 'zz/last.dll') }
                Start-Sleep -Milliseconds 700
                Assert ((Get-FileHash (Join-Path $app 'readme.txt')).Hash -eq
                    (Get-FileHash (Join-Path $Scratch 'payload/old/readme.txt')).Hash) 'Setup replaced files while the app was running.'
            }
            finally { $running.Dispose() }
            Assert-Code (Wait-Program $setup) 0
            Assert-Installed 'new'
        }
        Test-Case 'update gives up when the app stays open' {
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new' '/RESTARTAPP') 5 } finally { $running.Dispose() }
            Assert-Installed 'old'
            Assert ([IO.File]::ReadAllText($launches) -eq '') 'Setup opened a second copy of the app.'
        }
        Test-Case 'uninstall refuses while Windows protects one of its files' {
            Set-Renamable 'zz/last.dll' $false
            try { Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success with a file it could not remove.' }
            finally { Set-Renamable 'zz/last.dll' $true }
            Assert ((Read-Log).Contains('does not allow this file to be removed')) 'The log does not name the reason.'
            Assert-Installed 'old'
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'uninstall that fails part-way puts every file back' {
            # A folder in the way of the last file stops the removal after the others have moved.
            Write-Text (Join-Path $backup 'zz/last.dll/notes.txt')
            Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success with a file it could not remove.'
            Assert ((Read-Log).Contains('Previous application files restored')) 'Uninstall failed before it moved anything.'
            Assert-Installed 'old' 'install-backup/zz/last.dll/notes.txt'
            Remove-Item -LiteralPath $backup -Recurse
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'a second Setup is refused while one is running' {
            $setup = [Threading.Mutex]::new($false, "${id}Setup")
            try { Assert-Code (Invoke-Setup 'new') 1 } finally { $setup.Dispose() }
            Assert-Installed 'old'
        }
        Test-Case 'channel switch that fails part-way restores every file and the channel' {
            Set-Renamable 'zz/last.dll' $false
            try { Assert-Code (Invoke-Setup 'cuda') 5 } finally { Set-Renamable 'zz/last.dll' $true }
            Assert ((Read-Log).Contains('Previous application files restored')) 'The swap failed before it moved anything.'
            Assert-Installed 'old'
        }
        Test-Case 'uninstall refuses while the app or a bundled program is running' {
            $running = Hold-Mutex
            try { Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success while the app was running.' }
            finally { $running.Dispose() }
            Assert-Installed 'old'
            $helper = Start-Helper
            try { Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success while a program was running.' }
            finally { Stop-Helper $helper }
            Assert-Installed 'old'
            $setup = [Threading.Mutex]::new($false, "${id}Setup")
            try { Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success while Setup was running.' }
            finally { $setup.Dispose() }
            Assert-Installed 'old'
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
    }

    'recovery' {
        Test-Case 'update after Setup was stopped during the swap' {
            Stop-SetupDuringSwap
            $leftover = @(Get-Temporaries)
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new' $leftover
        }
        Test-Case 'files named like temporary files survive a stopped Setup, a retry and an uninstall' {
            foreach ($file in $lookalikes) { Write-Text (Join-Path $app $file) }
            Stop-SetupDuringSwap
            # The stopped Setup can leave some of its own, and nothing tells the two apart.
            $kept = @(Get-Temporaries)
            foreach ($file in $lookalikes) { Assert ($file -in $kept) "The stopped Setup removed $file." }
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { $running.Dispose() }
            Assert-Installed 'old' ($kept + 'install-files.pending', 'asr/cohere.dll')
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new' $kept
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed $kept
            foreach ($file in $lookalikes) {
                Assert ([IO.File]::ReadAllText((Join-Path $app $file)) -eq 'Not part of the application.') "$file changed."
            }
        }
        Test-Case 'failed retry after an interrupted swap restores the previous version' {
            Stop-SetupDuringSwap
            $leftover = @(Get-Temporaries)
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { $running.Dispose() }
            # What the stopped Setup added stays listed as pending until an install succeeds.
            Assert-Installed 'old' ($leftover + 'install-files.pending', 'asr/cohere.dll')
            Assert-Code (Invoke-Setup 'old') 0
            Assert-Installed 'old' $leftover
        }
        Test-Case 'originals survive when the first attempt to restore them is incomplete' {
            $file = $null
            Set-Renamable 'zz/last.dll' $false
            try {
                $setup = Start-Setup 'new' '/RESTARTAPP', "/DIR=$app"
                Wait-Until 'the swap to begin' { Test-Path -LiteralPath (Join-Path $backup 'asr/transcribe.dll') }
                $file = [IO.File]::Open((Join-Path $backup 'asr/transcribe.dll'), 'Open', 'Read', 'Read')
                Assert-Code (Wait-Program $setup) 5
            }
            finally {
                Set-Renamable 'zz/last.dll' $true
                if ($file) { $file.Dispose() }
            }
            $log = Read-Log
            foreach ($sentence in 'could not be fully restored', 'was not updated.', 'needs repair') {
                Assert $log.Contains($sentence) "The Setup log is missing '$sentence'."
            }
            Assert (-not $log.Contains('unchanged.')) 'The log calls an incomplete restore unchanged.'
            Assert (Test-Path -LiteralPath $pending) 'An incomplete restore must leave its pending inventory.'
            $original = Get-Tree (Join-Path $Scratch 'payload/old')
            foreach ($name in $original.Keys) {
                $folder = $name -eq 'asr/transcribe.dll' ? $backup : $app
                Assert ((Get-FileHash -LiteralPath (Join-Path $folder $name)).Hash -eq $original[$name]) "The original $name was lost."
            }
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { $running.Dispose() }
            Assert-Installed 'old' 'install-files.pending'
        }
        Test-Case 'a leftover backup in use is refused and never restored' {
            # Without a pending inventory the last install finished, so this backup is out of date.
            foreach ($name in 'asr/transcribe.dll', 'readme.txt') { Write-Text (Join-Path $backup $name) 'out of date' }
            $file = [IO.File]::Open((Join-Path $backup 'asr/transcribe.dll'), 'Open', 'Read', 'Read')
            try {
                Assert-Code (Invoke-Setup 'new') 7, 8
                Assert ((Read-Log).Contains('earlier update are still in use')) 'The Setup log does not name the reason.'
                Assert-Installed 'old' 'install-backup/asr/transcribe.dll'
                Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success with a leftover file in use.'
                Assert ((Read-Log).Contains('earlier update are still in use')) 'The uninstall log does not name the reason.'
                Assert-Installed 'old' 'install-backup/asr/transcribe.dll'
            }
            finally { $file.Dispose() }
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { $running.Dispose() }
            Assert-Installed 'old'
        }
        Test-Case 'a leftover backup that Windows will not describe is not taken as gone' {
            $hidden = Join-Path $backup 'readme.txt'
            Write-Text $hidden 'out of date'
            # Reading a file's attributes takes this right on the file or the right to list its folder.
            Set-Denied $hidden 'RA' $true
            try {
                Set-Denied $backup 'RD' $true
                try { Assert-Code (Invoke-Setup 'new') 7, 8 } finally { Set-Denied $backup 'RD' $false }
            }
            finally { Set-Denied $hidden 'RA' $false }
            Assert ((Read-Log).Contains('earlier update are still in use')) 'The Setup log does not name the reason.'
            Assert-Installed 'old' 'install-backup/readme.txt'
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new'
        }
        Test-Case 'interrupted swap with damaged inventories' {
            Stop-SetupDuringSwap
            $leftover = @(Get-Temporaries)
            foreach ($path in $pending, (Join-Path $app 'install-files.txt')) {
                if (Test-Path -LiteralPath $path) { [IO.File]::WriteAllBytes($path, [byte[]]::new(400)) }
            }
            Assert-Code (Invoke-Setup 'new') 0
            # Without an inventory, files only the previous version owned are no longer known.
            Assert-Installed 'new' ($leftover + 'parakeet.dll', 'native/vulkan/gone.dll')
        }
        Test-Case 'uninstall after an interrupted swap' {
            foreach ($file in $lookalikes) { Write-Text (Join-Path $app $file) }
            Stop-SetupDuringSwap
            $kept = @(Get-Temporaries)
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed $kept
            foreach ($file in $lookalikes) { Assert ($file -in $kept) "The stopped Setup removed $file." }
        }
        Test-Case 'an uninstall that was stopped part-way is restored by the next Setup' {
            $kept = $lookalikes + 'install-backup/zz/notes.txt'
            foreach ($file in $kept) { Write-Text (Join-Path $app $file) }
            Stop-UninstallDuringMove
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { $running.Dispose() }
            Assert-Installed 'old' ($kept + 'install-files.pending')
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new' $kept
        }
        Test-Case 'an uninstall that was stopped part-way can be repeated' {
            $kept = $lookalikes + 'install-backup/zz/notes.txt'
            foreach ($file in $kept) { Write-Text (Join-Path $app $file) }
            Stop-UninstallDuringMove
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed $kept
        }
        Test-Case 'uninstall puts the files back when it cannot remove its list of them' {
            Write-Text $pending "readme.txt`r`n"
            $file = Lock-File 'install-files.pending'
            try { Assert ((Invoke-Uninstall) -ne 0) 'Uninstall deleted files that were still listed as pending.' }
            finally { $file.Dispose() }
            Assert ((Read-Log).Contains('could not remove the list of files to put back')) 'The log does not name the reason.'
            Assert-Installed 'old' 'install-files.pending'
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'uninstall moves nothing when it cannot save its list of files' {
            # A folder with the name of the inventory stands in for a disk with no room for it.
            Write-Text (Join-Path $pending 'notes.txt')
            Assert ((Invoke-Uninstall) -ne 0) 'Uninstall went on without a list of the files it moves.'
            Assert ((Read-Log).Contains('could not save the list of files to remove')) 'The log does not name the reason.'
            Assert-Installed 'old' 'install-files.pending/notes.txt'
            Remove-Item -LiteralPath $pending -Recurse
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'damaged inventory does not block an update or an uninstall' {
            [IO.File]::WriteAllBytes((Join-Path $app 'install-files.txt'), [byte[]]::new(400))
            Assert-Code (Invoke-Setup 'old') 0
            Assert-Installed 'old'
            [IO.File]::WriteAllBytes((Join-Path $app 'install-files.txt'), [byte[]]::new(400))
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'fresh install that fails leaves nothing behind' -Empty {
            $running = Hold-Mutex
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { $running.Dispose() }
            Assert (-not (Test-Path -LiteralPath $app)) 'The failed install left its folder behind.'
        }
        Test-Case 'low disk space is refused, reported and leaves the app open' {
            # An older app passes no log path, so Setup shows the message itself.
            $setup = Start-Program (Join-Path $home_ 'setup/large.exe') ($silent + '/RESTARTAPP', "/DIR=$app")
            Close-Dialog "$id update" 2
            Assert-Code (Wait-Program $setup) 7, 8
            Wait-Until 'the app to reopen' { [IO.File]::ReadAllText($launches) -eq "launched `n" }
            Assert-Installed 'old'
            $log = [IO.File]::ReadAllText((Get-ChildItem -LiteralPath $temp -Filter 'Setup Log*.txt').FullName)
            Assert $log.Contains('of free disk space') 'The log does not name the disk space problem.'
        }
        Test-Case 'failed in-app update reopens the app and logs what the app reads' {
            $file = Lock-File 'asr/transcribe.dll'
            try { Assert-Code (Invoke-Setup 'new' '/RESTARTAPP', "/DIR=$app") 5 } finally { $file.Dispose() }
            Wait-Until 'the app to reopen' { [IO.File]::ReadAllText($launches) -eq "launched `n" }
            Assert-Installed 'old'
            # UpdateAttemptStore.cs looks for these sentences.
            foreach ($sentence in 'was not updated.', 'previous application files are unchanged.', 'installed version is unchanged.') {
                Assert (Read-Log).Contains($sentence) "The Setup log is missing '$sentence'"
            }
        }
    }

    'foreign' {
        Test-Case 'files that users added survive an update and an uninstall' {
            $kept = 'notes.txt', 'asr/notes.txt', 'is-0A1B2C3D4E.tmp', 'install-staging/notes.txt',
            'install-staging/is-0A1B2C3D4E.tmp', 'install-backup/notes.txt', 'install-backup/asr/notes.txt'
            foreach ($file in $kept) { Write-Text (Join-Path $app $file) }
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new' $kept
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed $kept
        }
        Test-Case 'a failed update keeps files that users added' {
            $kept = 'notes.txt', 'install-staging/notes.txt', 'install-backup/notes.txt'
            foreach ($file in $kept) { Write-Text (Join-Path $app $file) }
            Set-Renamable 'zz/last.dll' $false
            try { Assert-Code (Invoke-Setup 'new') 5 } finally { Set-Renamable 'zz/last.dll' $true }
            Assert-Installed 'old' $kept
        }
        Test-Case 'a linked folder in the staging area is refused' {
            Write-Text (Join-Path $outside 'transcribe.dll')
            [void] [IO.Directory]::CreateDirectory($staging)
            New-Item -ItemType Junction -Path (Join-Path $staging 'asr') -Target $outside | Out-Null
            Assert-Code (Invoke-Setup 'new') 7, 8
            Assert ((Get-Tree $outside).Count -eq 1) 'Setup wrote through a linked folder.'
            Assert ([IO.File]::ReadAllText((Join-Path $outside 'transcribe.dll')) -eq 'Not part of the application.') 'Setup changed a linked file.'
        }
        Test-Case 'a linked folder in the backup area is refused' {
            Write-Text (Join-Path $outside 'transcribe.dll')
            [void] [IO.Directory]::CreateDirectory($backup)
            $link = Join-Path $backup 'asr'
            New-Item -ItemType Junction -Path $link -Target $outside | Out-Null
            Assert-Code (Invoke-Setup 'new') 7, 8
            Assert-Installed 'old'
            Assert ((Invoke-Uninstall) -ne 0) 'Uninstall reported success with a link in the way.'
            Assert ((Read-Log).Contains('A folder or link is in the way')) 'The uninstall log does not name the reason.'
            Assert-Installed 'old'
            Assert ((Get-Tree $outside).Count -eq 1) 'A file was moved through a linked folder.'
            Assert ([IO.File]::ReadAllText((Join-Path $outside 'transcribe.dll')) -eq 'Not part of the application.') 'A linked file changed.'
            [IO.Directory]::Delete($link)
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
        }
        Test-Case 'a folder with the name of an application file is refused' {
            $kept = 'install-staging/readme.txt/notes.txt', 'install-backup/readme.txt/notes.txt'
            foreach ($file in $kept) {
                Write-Text (Join-Path $app $file)
                Assert-Code (Invoke-Setup 'new') 7, 8
                Assert ((Read-Log).Contains('blocks this application file')) 'The Setup log does not name the reason.'
                Assert-Installed 'old' $file
                Remove-Item -LiteralPath (Join-Path $app ($file -split '/')[0]) -Recurse
            }
        }
        Test-Case 'a linked application folder is not followed' {
            Remove-Item -LiteralPath (Join-Path $app 'native/vulkan') -Recurse
            Write-Text (Join-Path $outside 'gone.dll')
            New-Item -ItemType Junction -Path (Join-Path $app 'native/vulkan') -Target $outside | Out-Null
            Assert-Code (Invoke-Setup 'new') 0
            Assert (Test-Path -LiteralPath (Join-Path $outside 'gone.dll')) 'The update deleted a file through a link.'
            Assert-Code (Invoke-Uninstall) 0
            Assert (Test-Path -LiteralPath (Join-Path $outside 'gone.dll')) 'Uninstall deleted a file through a link.'
        }
        Test-Case 'inventory entries outside the installation are ignored' {
            Write-Text (Join-Path $home_ 'keep.txt')
            Write-Text (Join-Path $outside 'keep.txt')
            Add-Content -LiteralPath (Join-Path $app 'install-files.txt') -Encoding utf8 -Value @(
                '..\keep.txt', "$outside\keep.txt", 'asr\..\..\outside\keep.txt', '\keep.txt', 'unins000.dat')
            Assert-Code (Invoke-Setup 'new') 0
            Assert-Installed 'new'
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
            foreach ($path in (Join-Path $home_ 'keep.txt'), (Join-Path $outside 'keep.txt')) {
                Assert (Test-Path -LiteralPath $path) "$path was deleted."
            }
        }
        Test-Case 'uninstall removes downloaded updates and nothing else in their folders' {
            Write-Text (Join-Path $temp "$id-update-one/Setup.exe")
            Write-Text (Join-Path $temp "$id-update-two/Setup.exe")
            Write-Text (Join-Path $temp "$id-update-two/notes.txt")
            Write-Text (Join-Path $temp 'another-update-one/Setup.exe')
            Assert-Code (Invoke-Uninstall) 0
            Assert-Removed
            Assert (-not (Test-Path -LiteralPath (Join-Path $temp "$id-update-one"))) 'A downloaded update was left behind.'
            Assert (-not (Test-Path -LiteralPath (Join-Path $temp "$id-update-two/Setup.exe"))) 'A downloaded installer was left behind.'
            foreach ($file in "$id-update-two/notes.txt", 'another-update-one/Setup.exe') {
                Assert (Test-Path -LiteralPath (Join-Path $temp $file)) "$file was deleted."
            }
        }
        Test-Case 'an installation by the previous installer must be removed first' -Empty {
            Write-Text (Join-Path $home_ 'legacy/current/Uindosill.exe')
            Assert-Code (Invoke-Setup 'new') 7, 8
            Assert (-not (Test-Path -LiteralPath $app)) 'Setup installed beside the older version.'
        }
    }
}
