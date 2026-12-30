<#
.SYNOPSIS
    Check the packaging and vendoring scripts against small stand-in files.
.DESCRIPTION
    Copies the scripts into a scratch repository, points their pins at tiny archives made here, and
    runs them. Nothing is downloaded, installed or compiled by a real packaging tool, and nothing
    outside the scratch folder is written.

    The checks run in a second process with a time limit, and only so many files may be hashed, so a
    script that never finishes fails here instead of filling the disk. The scratch folder is removed
    whatever happens.
.EXAMPLE
    pwsh -NoProfile -File scripts/check-packaging-scripts.ps1
#>
[CmdletBinding()]
param(
    # A run takes a few seconds.
    [ValidateRange(1, 600)]
    [int] $TimeoutSeconds = 60,

    # Keeps the scratch folder for a look at what failed.
    [switch] $KeepFiles,

    # Used by the script to run the checks themselves.
    [Parameter(DontShow)]
    [string] $Scratch
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $Scratch) {
    $Scratch = Join-Path ([IO.Path]::GetTempPath()) ('uindosill-packaging-check-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME ($IsWindows ? 'pwsh.exe' : 'pwsh')))
    $start.UseShellExecute = $false
    foreach ($argument in '-NoProfile', '-NonInteractive', '-File', $PSCommandPath, '-Scratch', $Scratch) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) { throw "The packaging script checks did not finish in $TimeoutSeconds seconds." }
        if ($process.ExitCode -ne 0) { throw 'The packaging script checks failed.' }
    }
    finally {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
        if ($KeepFiles) { Write-Host "Scratch files: $Scratch" }
        elseif (Test-Path -LiteralPath $Scratch) { Remove-Item -LiteralPath $Scratch -Recurse -Force }
    }
    return
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$source = Split-Path -Parent $PSScriptRoot
$root = $Scratch
$repo = Join-Path $root 'repo'
$scripts = Join-Path $repo 'scripts'
$temp = Join-Path $root 'temp'
$pack = 'uindosill-python-cuda-win-x64.zip'
$script:cases = 0

# The scripts under test run inside this one, so they find these functions before the real commands.
$hashing = @{ done = 0; most = 500 }
function Get-FileHash {
    param([string] $LiteralPath, [IO.Stream] $InputStream, [string] $Algorithm)
    if (++$hashing.done -gt $hashing.most) { throw 'Too many files were hashed.' }
    Microsoft.PowerShell.Utility\Get-FileHash @PSBoundParameters
}
foreach ($name in 'Invoke-WebRequest', 'Invoke-RestMethod', 'Start-Process', 'curl.exe', 'nvidia-smi') {
    Set-Item -Path "function:$name" -Value ([scriptblock]::Create("throw 'This check must not run $name.'"))
}

# Lets a script hash only this many more files.
function Limit-Hashing([int] $More, [scriptblock] $Body) {
    $hashing.most = $hashing.done + $More
    try { & $Body } finally { $hashing.most = $hashing.done + 500 }
}

function Assert-That([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-Throws([string] $Expected, [scriptblock] $Body) {
    try { & $Body *> $null }
    catch {
        Assert-That ($_.Exception.Message -like "*$Expected*") "Expected '$Expected', got: $($_.Exception.Message)"
        return
    }
    throw "Expected a failure containing '$Expected'."
}

function Test-Case([string] $Name, [scriptblock] $Body) {
    & $Body
    $script:cases++
    Write-Host "  pass  $Name"
}

function Write-Text([string] $Path, [string] $Text) {
    [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Text)
}

function Read-Text([string] $Path) { [IO.File]::ReadAllText($Path) }
function Get-Digest([string] $Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Get-Names([string] $Path) { (Get-ChildItem -LiteralPath $Path -File -Force | Sort-Object Name).Name -join ',' }

function Get-State([string] $Path) {
    (Get-ChildItem -LiteralPath $Path -File -Force -Recurse | Sort-Object FullName |
        ForEach-Object { "$($_.FullName) $([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($_.FullName))))" }) -join "`n"
}

function New-Zip([string] $Path, [hashtable] $Files) {
    $folder = Join-Path $root ([Guid]::NewGuid().ToString('N'))
    foreach ($name in $Files.Keys) { Write-Text (Join-Path $folder $name) $Files[$name] }
    [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::Delete($Path)
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, $Path)
}

# Copies a script into the scratch repository with some of its pinned values replaced.
function Copy-Script([string] $Name, [hashtable] $Replace = @{}) {
    $text = Read-Text (Join-Path $PSScriptRoot $Name)
    foreach ($old in $Replace.Keys) {
        Assert-That $text.Contains($old) "$Name no longer contains '$old', so this check needs an update."
        $text = $text.Replace($old, [string] $Replace[$old])
    }
    Write-Text (Join-Path $scripts $Name) $text
    Join-Path $scripts $Name
}

function Get-FunctionText([string] $Name, [string] $Function) {
    $tokens = $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $Name), [ref] $tokens, [ref] $errors)
    $found = @($ast.FindAll({ $args[0] -is [Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq $Function }, $true))
    Assert-That ($found.Count -eq 1) "$Name has no single function $Function."
    $found[0].Extent.Text
}

[void] [IO.Directory]::CreateDirectory($temp)
foreach ($name in 'TEMP', 'TMP', 'TMPDIR') { [Environment]::SetEnvironmentVariable($name, $temp) }

# ---- vendor-cuda.ps1 ----
# First, because a type that a session has loaded cannot fail to compile in it again.
$inspect = Copy-Script 'vendor-cuda.ps1'
$cudaFiles = Join-Path $root 'cuda-files'
[void] [IO.Directory]::CreateDirectory($cudaFiles)

function New-Fatbin([string] $Name, [bool] $Valid) {
    $bytes = [byte[]]::new(1MB + 64)
    [byte[]] $magic = 0x50, 0xED, 0x55, 0xBA
    $magic.CopyTo($bytes, 0)
    [BitConverter]::GetBytes([uint16] ($Valid ? 1 : 9)).CopyTo($bytes, 4)
    [BitConverter]::GetBytes([uint16] 16).CopyTo($bytes, 6)
    [BitConverter]::GetBytes([long] 0x20).CopyTo($bytes, 8)
    # One PTX entry for compute_86 with no payload.
    [BitConverter]::GetBytes([uint16] 1).CopyTo($bytes, 16)
    [BitConverter]::GetBytes([int] 0x20).CopyTo($bytes, 20)
    [BitConverter]::GetBytes([int] 86).CopyTo($bytes, 44)
    [IO.File]::WriteAllBytes((Join-Path $cudaFiles $Name), $bytes)
}
New-Fatbin 'parsed.dll' $true
New-Fatbin 'rejected.dll' $false

if (-not ('FatbinScanner' -as [type])) {
    Test-Case 'the CUDA scan reports that its reader did not compile' {
        function Add-Type { throw 'the compiler failed' }
        Assert-Throws 'the compiler failed' { & $inspect -InspectOnly -Destination $cudaFiles }
    }
}
Test-Case 'the CUDA scan counts containers in a library where none parsed' {
    $output = & $inspect -InspectOnly -Destination $cudaFiles 6>&1 | Out-String
    Assert-That ($output -match '1 container\(s\) were rejected') "The rejected container is not in the verdict: $output"
}

# ---- bundle-python-cuda.ps1 ----
$cudaBundler = Copy-Script 'bundle-python-cuda.ps1'
$requirements = Join-Path $repo 'python/requirements-bundle.txt'
Write-Text $requirements (Read-Text (Join-Path $source 'python/requirements-bundle.txt'))
$pins = @{}
foreach ($name in 'torch', 'torchaudio', 'torchcodec') {
    Assert-That ((Read-Text $requirements) -match "(?m)^$name==([0-9.]+)\s*$") "$name is not pinned."
    $pins[$name] = $Matches[1]
}

function New-SitePackages([string] $Path, [hashtable] $Versions) {
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
    foreach ($name in $pins.Keys) {
        # Text that does not compress well, so that the archive is big enough to split.
        Write-Text (Join-Path $Path "$name/__init__.py") "# $name $(-join (1..40 | ForEach-Object { [Guid]::NewGuid() }))"
        $version = $Versions.ContainsKey($name) ? $Versions[$name] : "$($pins[$name])+cu130"
        if ($version) { Write-Text (Join-Path $Path "$name-$version.dist-info/METADATA") "Version: $version" }
    }
    # Its distribution name starts with one of the three.
    Write-Text (Join-Path $Path 'torch_audiomentations-0.12.0.dist-info/METADATA') 'Version: 0.12.0'
}
$venv = Join-Path $root 'venv'
$site = Join-Path $venv 'Lib/site-packages'
$unpacked = Join-Path $root 'unpacked'
$releases = Join-Path $root 'releases'

Test-Case 'packing the CUDA download keeps the other release files' {
    New-SitePackages $site @{}
    foreach ($name in 'UindosillDesktop-win-Setup.exe', 'uindosill-python-win-x64.zip', 'nested/keep.txt') {
        Write-Text (Join-Path $releases $name) "old $name"
    }
    # The second pack has fewer parts than the first.
    foreach ($size in 300, 400) {
        & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $releases -PartSizeBytes $size *> $null
    }
    foreach ($name in 'UindosillDesktop-win-Setup.exe', 'uindosill-python-win-x64.zip', 'nested/keep.txt') {
        Assert-That ((Read-Text (Join-Path $releases $name)) -eq "old $name") "$name changed."
    }
    $manifest = Read-Text (Join-Path $releases 'manifest.json') | ConvertFrom-Json
    $expected = @('UindosillDesktop-win-Setup.exe', 'uindosill-python-win-x64.zip', 'manifest.json') + $manifest.parts.fileName
    Assert-That ((Get-Names $releases) -eq (($expected | Sort-Object) -join ',')) "Unexpected release files: $(Get-Names $releases)"
    $whole = Join-Path $root 'whole.zip'
    $stream = [IO.File]::Create($whole)
    try {
        foreach ($part in $manifest.parts) {
            $path = Join-Path $releases $part.fileName
            Assert-That ((Get-Digest $path) -eq $part.sha256) "$($part.fileName) does not match its digest."
            $bytes = [IO.File]::ReadAllBytes($path)
            Assert-That ($bytes.Length -eq $part.sizeBytes -and $bytes.Length -le 400) "$($part.fileName) has the wrong size."
            $stream.Write($bytes, 0, $bytes.Length)
        }
    }
    finally { $stream.Dispose() }
    Assert-That ($manifest.parts.Count -gt 1) 'The pack was not split.'
    Assert-That ((Get-Digest $whole) -eq $manifest.archiveSha256) 'The parts do not make up the archive.'
    Assert-That ($manifest.packages.torchcodec -eq "$($pins.torchcodec)+cu130") 'The manifest has the wrong versions.'
    Assert-That (Test-Path -LiteralPath (Join-Path $site 'torch/__init__.py')) 'The source environment changed.'
}
Test-Case 'a part size that cannot work is refused before anything is touched' {
    $before = Get-State $releases
    foreach ($size in 0, -1, 2GB) {
        Assert-Throws 'PartSizeBytes' {
            Limit-Hashing 20 {
                & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $releases -PartSizeBytes $size
            }
        }
    }
    Assert-That ((Get-State $releases) -eq $before) 'The release files changed.'
    Assert-That (Test-Path -LiteralPath (Join-Path $unpacked 'torch/__init__.py')) 'The earlier pack was removed.'
}
Test-Case 'files that are not from an earlier pack are neither replaced nor deleted' {
    $manifest = Join-Path $releases 'manifest.json'
    $ours = Read-Text $manifest
    $first = Join-Path $releases "$pack.001"
    $part = [IO.File]::ReadAllBytes($first)
    # A run that gets as far as rebuilding the pack deletes this.
    Write-Text (Join-Path $unpacked 'earlier.txt') 'earlier'
    foreach ($case in @(
            @{ path = $manifest; text = '{ "name": "another tool", "parts": [] }' }
            @{ path = $manifest; text = '[1, 2]' }
            @{ path = $manifest; text = 'not JSON' }
            @{ path = $manifest; text = '' }
            @{ path = $manifest; text = $null }
            @{ path = $first; text = 'changed since it was packed' }
            @{ path = $pack; text = 'a whole archive' }
            @{ path = "$pack.099"; text = 'a part that no manifest lists' }
            @{ path = "$pack.099/notes.txt"; text = 'a folder with the name of a part' })) {
        $path = [IO.Path]::Combine($releases, $case.path)
        # Without a manifest, the parts beside it cannot be told from someone else's.
        if ($null -eq $case.text) { Remove-Item -LiteralPath $path } else { Write-Text $path $case.text }
        $before = Get-State $root
        Assert-Throws 'not from an earlier pack' {
            & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $releases -PartSizeBytes 400
        }
        Assert-That ((Get-State $root) -eq $before) "A refused run changed files ($($case.path): $($case.text))."
        Get-ChildItem -LiteralPath $releases -Filter "$pack*" | Where-Object Name -in $pack, "$pack.099" | Remove-Item -Recurse
        Write-Text $manifest $ours
        [IO.File]::WriteAllBytes($first, $part)
    }
}
Test-Case 'a file that arrives while packing is not replaced' {
    $folder = Join-Path $root 'arrives'
    # Hashing the archive comes after the first look at the folder and before the second.
    function Get-FileHash([string] $LiteralPath, [string] $Algorithm) {
        Write-Text (Join-Path $folder 'manifest.json') 'from another tool'
        Microsoft.PowerShell.Utility\Get-FileHash @PSBoundParameters
    }
    Assert-Throws 'not from an earlier pack' {
        & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $folder -PartSizeBytes 4000
    }
    Assert-That ((Get-Names $folder) -eq 'manifest.json') 'Parts were left beside a file from another tool.'
    Assert-That ((Read-Text (Join-Path $folder 'manifest.json')) -eq 'from another tool') 'The file was replaced.'
}
Test-Case 'a replacement that stops part-way can be repeated' {
    foreach ($stopAt in 1..4) {
        $moves = @{ left = $stopAt }
        function Move-Item {
            if (--$moves.left -eq 0) { throw 'stopped' }
            Microsoft.PowerShell.Management\Move-Item @args
        }
        # Its parts differ from the ones it replaces.
        Assert-Throws 'stopped' {
            & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $releases -PartSizeBytes 300
        }
        Remove-Item -LiteralPath function:Move-Item
        & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $releases -PartSizeBytes 400 *> $null
        $manifest = Read-Text (Join-Path $releases 'manifest.json') | ConvertFrom-Json
        foreach ($part in $manifest.parts) {
            Assert-That ((Get-Digest (Join-Path $releases $part.fileName)) -eq $part.sha256) "$($part.fileName) is not from the last run."
        }
    }
}
Test-Case 'packing that fails part-way leaves the release files as they were' {
    $before = Get-State $releases
    $earlierParts = @(Get-ChildItem -LiteralPath $releases -Filter "$pack.*").Count
    foreach ($case in @{ size = 400; expected = 'Too many files were hashed' }, @{ size = 1; expected = 'more than 999 parts' }) {
        Assert-Throws $case.expected {
            # The earlier parts, the whole zip and its first part, but not the second.
            Limit-Hashing ($earlierParts + 2) {
                & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $releases -PartSizeBytes $case.size
            }
        }
        Assert-That ((Get-State $releases) -eq $before) 'A failed run changed the release files.'
        Assert-That (-not (Get-ChildItem -LiteralPath $root -Filter 'unpacked.assets-*')) 'A failed run left its files behind.'
    }
}
Test-Case 'the package directory cannot be inside the pack' {
    foreach ($path in $unpacked, (Join-Path $unpacked 'assets')) {
        Assert-Throws 'is inside the pack' {
            & $cudaBundler -Destination $unpacked -FromVenv $venv -Package -PackageDirectory $path
        }
    }
    Assert-That (Test-Path -LiteralPath (Join-Path $unpacked 'torch/__init__.py')) 'The earlier pack was removed.'
}
Test-Case 'every package must be the pinned version, built for one CUDA version' {
    foreach ($case in @(
            @{ versions = @{ torch = "$($pins.torch)+cpu" }; expected = "torch is '$($pins.torch)+cpu', which is not a CUDA build" }
            @{ versions = @{ torchaudio = $pins.torchaudio }; expected = "torchaudio is '$($pins.torchaudio)', which is not a CUDA build" }
            @{ versions = @{ torchcodec = '0.0.1+cu130' }; expected = "torchcodec is '0.0.1+cu130' and" }
            @{ versions = @{ torchcodec = $null }; expected = 'Expected one torchcodec dist-info' }
            @{ versions = @{ torchaudio = "$($pins.torchaudio)+cu126" }; expected = 'built for one CUDA version' })) {
        New-SitePackages $site $case.versions
        Assert-Throws $case.expected { & $cudaBundler -Destination $unpacked -FromVenv $venv }
    }
    New-SitePackages $site @{}
    Write-Text (Join-Path $site 'torch-1.0.0+cu130.dist-info/METADATA') 'Version: 1.0.0'
    Assert-Throws 'Expected one torch dist-info' { & $cudaBundler -Destination $unpacked -FromVenv $venv }
}
Test-Case 'the pip staging directory is removed after success and failure' {
    $pip = Join-Path $root 'pip.ps1'
    New-SitePackages $site @{}
    Write-Text $pip "Copy-Item -Path '$site/*' -Destination `$args[4] -Recurse; exit 0"
    & $cudaBundler -Destination $unpacked -HostPython $pip *> $null
    Assert-That (Test-Path -LiteralPath (Join-Path $unpacked 'torch/__init__.py')) 'The pack was not assembled.'
    Write-Text $pip 'exit 1'
    Assert-Throws 'pip install failed' { & $cudaBundler -Destination $unpacked -HostPython $pip 3> $null }
    Assert-That (-not (Get-ChildItem -LiteralPath $temp)) 'A staging directory was left behind.'
}

# ---- package-windows.ps1 ----
Test-Case 'a damaged cached model is downloaded again' {
    . ([scriptblock]::Create((Get-FunctionText 'package-windows.ps1' 'Resolve-BundledModel')))
    function Write-Note([string] $Text) { }
    function Invoke-WebRequest([string] $Uri, [string] $OutFile) {
        $script:downloads++
        [IO.File]::WriteAllText($OutFile, $Uri)
    }
    $script:downloads = 0
    $cache = Join-Path $root 'model-cache'
    $good = Join-Path $root 'good.bin'
    $cached = Join-Path $cache 'model.bin'
    Write-Text $good 'right bytes'
    $entry = [pscustomobject]@{ fileName = 'model.bin'; sizeBytes = 11; sha256 = Get-Digest $good; url = 'right bytes' }
    foreach ($existing in 'wrong bytes', 'cut off') {
        Write-Text $cached $existing
        $script:downloads = 0
        Assert-That ((Resolve-BundledModel $entry $cache) -eq $cached) 'The cache path is wrong.'
        Assert-That ($script:downloads -eq 1 -and (Read-Text $cached) -eq 'right bytes') 'The damaged file was kept.'
    }
    [void] (Resolve-BundledModel $entry $cache)
    Assert-That ($script:downloads -eq 1) 'A good cached file was downloaded again.'
    [IO.File]::Delete($cached)
    $entry.url = 'wrong bytes'
    Assert-Throws 'Refusing to bundle it' { Resolve-BundledModel $entry $cache }
    $entry.url = 'cut off'
    Assert-Throws 'is 7 bytes and models.json pins 11' { Resolve-BundledModel $entry $cache }
    Assert-That (-not (Test-Path -LiteralPath $cached)) 'A download that failed its check entered the cache.'
}

Test-Case 'both installers compile at once and one failure stops the other' {
    . ([scriptblock]::Create((Get-FunctionText 'package-windows.ps1' 'Invoke-InstallerCompiler')))
    $folder = Join-Path $root 'compile'
    [void] [IO.Directory]::CreateDirectory($folder)
    $compiler = Join-Path $folder 'compiler.ps1'
    # Stands in for ISCC: each compile waits until the other one has started.
    Write-Text $compiler @'
param([string] $Channel, [string] $Other, [string] $Mode)
Set-Content "$PSScriptRoot/$Channel.started" ''
for ($i = 0; $i -lt 100 -and -not (Test-Path "$PSScriptRoot/$Other.started"); $i++) { Start-Sleep -Milliseconds 100 }
if ($i -eq 100) { "$Channel ran alone"; exit 4 }
if ($Mode -eq 'slow') { Start-Sleep -Seconds 30 }
if ($Mode -ne 'missing') { Set-Content "$PSScriptRoot/$Channel.exe" $Channel }
"$Channel warning"
exit ($Mode -eq 'fail' ? 2 : 0)
'@
    function Invoke-Pair([string] $First, [string] $Second) {
        Get-ChildItem -LiteralPath $folder -File | Where-Object Name -NE 'compiler.ps1' | Remove-Item
        Invoke-InstallerCompiler (Join-Path $PSHOME ($IsWindows ? 'pwsh.exe' : 'pwsh')) @(
            foreach ($pair in @('win', 'win-cuda', $First), @('win-cuda', 'win', $Second)) {
                [pscustomobject]@{ channel = $pair[0]; path = Join-Path $folder "$($pair[0]).exe"
                    arguments = @('-NoProfile', '-NonInteractive', '-File', $compiler) + $pair }
            })
    }
    $built = @(Invoke-Pair 'good' 'good' | Sort-Object channel)
    Assert-That (($built.channel -join ',') -eq 'win,win-cuda') "Built: $($built.channel -join ',')."
    Assert-That (($built.output -join ',') -eq 'win warning,win-cuda warning') 'The compiler output was mixed or lost.'
    foreach ($item in $built) { Assert-That ((Read-Text $item.path).Trim() -eq $item.channel) 'A result names the wrong file.' }

    $clock = [Diagnostics.Stopwatch]::StartNew()
    Assert-Throws "channel 'win'" { Invoke-Pair 'fail' 'slow' }
    Assert-Throws "channel 'win-cuda'" { Invoke-Pair 'slow' 'missing' }
    Assert-That ($clock.Elapsed.TotalSeconds -lt 25) 'A failed compile waited for the other one.'
    # A stopped stand-in leaves its .NET debugger sockets behind.
    Get-ChildItem -LiteralPath $temp | Remove-Item -Force
    Assert-Throws 'absent' { Invoke-InstallerCompiler (Join-Path $folder 'absent') @([pscustomobject]@{ channel = 'win'; path = 'none'; arguments = @() }) }
}

# ---- vendor-llm-natives.ps1 ----
Copy-Script 'vendor-download.ps1' | Out-Null
$archives = Join-Path $root 'archives'
$native = Join-Path $root 'native'
$documentation = Join-Path $repo 'docs/NATIVE-BINARIES.md'
Test-Case 'llama-server vendoring compares content and refuses leftover libraries' {
    $archive = Join-Path $archives 'llama-b10603-bin-win-vulkan-x64.zip'
    $licence = Join-Path $archives 'llama-b10603-LICENSE'
    New-Zip $archive @{ 'llama-server.exe' = 'server'; 'llama.dll' = 'library'; 'ggml-vulkan.dll' = 'vulkan'; 'llama-cli.exe' = 'tool' }
    Write-Text $licence 'licence text'
    $vendor = Copy-Script 'vendor-llm-natives.ps1' @{
        '34400125' = (Get-Item -LiteralPath $archive).Length
        '8e2fa4ef100af6e4a08f7d9cf9686ee40b1349e6c11933efd63f4e68f9261d2e' = Get-Digest $archive
        '$licenceLength = 1078' = "`$licenceLength = $((Get-Item -LiteralPath $licence).Length)"
        '94f29bbed6a22c35b992c5c6ebf0e7c92f13b836b90f36f461c9cf2f0f1d010d' = Get-Digest $licence
    }
    Write-Text $documentation (Get-Digest $archive)
    $arguments = @{ Backends = 'vulkan'; ArchiveDirectory = $archives; NativeRoot = $native }
    $drop = Join-Path $native 'win-x64/llm/vulkan'
    $complete = 'ggml-vulkan.dll,LICENSE,llama-server.exe,llama.dll'
    & $vendor @arguments *> $null
    & $vendor @arguments *> $null
    Assert-That ((Get-Names $drop) -eq $complete) "Unexpected files: $(Get-Names $drop)"

    Write-Text (Join-Path $drop 'llama.dll') 'LIBRARY'
    Assert-Throws 'differ from the archive' { & $vendor @arguments }
    Assert-That ((Read-Text (Join-Path $drop 'llama.dll')) -ceq 'LIBRARY') 'A file was replaced without -Force.'
    & $vendor @arguments -Force *> $null
    Assert-That ((Read-Text (Join-Path $drop 'llama.dll')) -ceq 'library') '-Force kept the old file.'

    foreach ($name in 'ggml-old.dll', 'notes.txt') { Write-Text (Join-Path $drop $name) 'old' }
    Assert-Throws 'does not carry: ggml-old.dll.' { & $vendor @arguments }
    Assert-That (Test-Path -LiteralPath (Join-Path $drop 'ggml-old.dll')) 'A file was removed without -Force.'
    & $vendor @arguments -Force *> $null
    Assert-That ((Get-Names $drop) -eq "$complete,notes.txt") "Unexpected files: $(Get-Names $drop)"
}

# ---- vendor-natives.ps1 ----
Test-Case 'speech library vendoring refuses leftover libraries' {
    $archive = Join-Path $archives 'transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz'
    $tree = Join-Path $root 'transcribe'
    $module = Join-Path $tree 'transcribe-native-windows-x86_64-cpu-vulkan'
    Write-Text (Join-Path $module 'contract.json') '{"version":"0.6.0","header_hash":"bbf5386cbd965136"}'
    foreach ($name in 'transcribe.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'ggml-cpu-x64.dll', 'licenses/LICENSE',
        'licenses/ggml/LICENSE', 'licenses/src/third_party/miniz/LICENSE', 'licenses/src/third_party/silero_vad/LICENSE') {
        Write-Text (Join-Path $module $name) $name
    }
    $file = [IO.File]::Create($archive)
    try {
        $gzip = [IO.Compression.GZipStream]::new($file, [IO.Compression.CompressionMode]::Compress)
        try { [Formats.Tar.TarFile]::CreateFromDirectory($tree, $gzip, $false) } finally { $gzip.Dispose() }
    }
    finally { $file.Dispose() }
    $digest = 'd30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f'
    $vendor = Copy-Script 'vendor-natives.ps1' @{ '18044508' = (Get-Item -LiteralPath $archive).Length; $digest = Get-Digest $archive }
    Write-Text $documentation ((Read-Text (Join-Path $source 'docs/NATIVE-BINARIES.md')) + (Get-Digest $archive))
    $arguments = @{ Backends = 'cpu'; ArchiveDirectory = $archives; NativeRoot = $native }
    $drop = Join-Path $native 'win-x64/asr'
    & $vendor @arguments *> $null
    $complete = Get-Names $drop
    Write-Text (Join-Path $drop 'parakeet.dll') 'old'
    Assert-Throws 'does not carry: parakeet.dll.' { & $vendor @arguments }
    Assert-That (Test-Path -LiteralPath (Join-Path $drop 'parakeet.dll')) 'A file was removed without -Force.'
    & $vendor @arguments -Force *> $null
    & $vendor @arguments *> $null
    Assert-That ((Get-Names $drop) -eq $complete) "Unexpected files: $(Get-Names $drop)"
    Assert-That (-not (Get-ChildItem -LiteralPath $temp)) 'A staging directory was left behind.'
}

# ---- spike-llama-server.ps1 ----
# The run stops at the model digest, which comes before anything is started.
Test-Case 'the llama-server spike separates CUDA versions and checks an expected digest' {
    $spike = Copy-Script 'spike-llama-server.ps1'
    $model = Join-Path $root 'model.gguf'
    Write-Text $model 'model'
    $store = Join-Path $root 'llama-archives'
    foreach ($version in '13.3', '99.9') {
        New-Zip (Join-Path $store "llama-fixture-bin-win-cuda-$version-x64.zip") @{ 'llama-server.exe' = 'server' }
    }
    New-Zip (Join-Path $store 'cudart-llama-bin-win-cuda-99.9-x64.zip') @{ 'bin/cudart64_99.dll' = 'new' }
    $unpack = Join-Path $repo 'runs/llama-fixture/cuda-99.9'
    Write-Text (Join-Path $unpack 'cudart64_99.dll') 'old'
    $arguments = @{ ModelPath = $model; Release = 'fixture'; ArchiveDirectory = $store; SkipDownload = $true
                    SkipScan = $true; SkipModelHash = $true; ExpectedModelSha256 = '0' * 64 }
    Assert-Throws 'Model hashed to' { & $spike @arguments -CudaVersion '99.9' }
    Assert-That ((Get-Names $unpack) -eq 'cudart64_99.dll,llama-server.exe') "Unexpected files: $(Get-Names $unpack)"
    Assert-That ((Read-Text (Join-Path $unpack 'cudart64_99.dll')) -eq 'new') 'An older runtime was kept.'
    # measure-answers.ps1 looks for the default version here.
    New-Zip (Join-Path $store 'cudart-llama-bin-win-cuda-13.3-x64.zip') @{ 'cudart64_13.dll' = 'not the pinned archive' }
    Assert-Throws 'Not the archive upstream serves' { & $spike @arguments }
    Assert-That (Test-Path -LiteralPath (Join-Path $repo 'runs/llama-fixture/cuda/llama-server.exe')) 'The default directory moved.'
}

# ---- bundle-python.ps1 ----
Test-Case 'a missing lock can be written, and the handshake script is removed' {
    $embedded = Join-Path $root 'python-embed.zip'
    New-Zip $embedded @{ 'python.exe' = 'interpreter'; 'python312._pth' = "python312.zip`n." }
    $bundler = Copy-Script 'bundle-python.ps1' @{
        '11133606' = (Get-Item -LiteralPath $embedded).Length
        '4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3' = Get-Digest $embedded
    }
    foreach ($name in 'serve.py', 'translator/parity-reference.json', 'translator/parity-sources.json',
        'translator/parity-reference.fugumt-ja-en.json', 'translator/parity-sources.fugumt-ja-en.json') {
        Write-Text (Join-Path $repo "python/uindosill_engines/$name") $name
    }
    Write-Text (Join-Path $repo 'python/uindosill_engines/protocol.py') "PROTOCOL_VERSION = 2`n"
    $python = Join-Path $root 'python.ps1'
    Write-Text $python @'
if ($args[0] -eq '-c') { '3.12' }
elseif ($args[2] -eq 'freeze') { 'einops==0.8.2'; 'torch==2.13.0+cpu' }
elseif ($args[0] -like '*handshake*') { "handshake $(Test-Path -LiteralPath $args[0])" }
exit 0
'@
    $lock = Join-Path $repo 'python/requirements-bundle.lock.txt'
    $arguments = @{ Destination = (Join-Path $root 'python'); HostPython = $python; ArchivePath = $embedded; WriteLock = $true }
    $output = & $bundler @arguments 6>&1 | Out-String
    Assert-That ($output -match 'handshake True') 'The handshake did not run.'
    Assert-That (-not (Get-ChildItem -LiteralPath $temp)) 'The handshake script was left behind.'
    $lines = @(Get-Content -LiteralPath $lock)
    Assert-That ($lines[0].StartsWith('#') -and $lines[-1] -eq 'einops==0.8.2') "Unexpected lock: $($lines -join '|')"
    Write-Text $lock "# kept`n`nold==1.0`n"
    & $bundler @arguments *> $null
    Assert-That ((Get-Content -LiteralPath $lock) -join '|' -eq '# kept||einops==0.8.2') 'The lock header was not kept.'
}

# The handshake starts <bundle>/python.exe, which only a system with scripts as programs can fake.
$python = Get-Command python3 -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $IsWindows -and $python) {
    Test-Case 'the handshake needs both replies and a clean exit' {
        $tokens = $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'bundle-python.ps1'), [ref] $tokens, [ref] $errors)
        $text = $ast.Find({ $args[0] -is [Management.Automation.Language.AssignmentStatementAst] -and "$($args[0].Left)" -eq '$handshake' }, $true)
        $probe = Join-Path $root 'handshake.py'
        Write-Text $probe $text.Right.Expression.Value
        $bundle = Join-Path $root 'handshake'
        $child = Join-Path $bundle 'python.exe'
        $bootstrap = Join-Path $source 'src/Parakeet.Engine.Python/sidecar_bootstrap.py'
        $hello = '{"id":1,"type":"result","protocol":2}'
        $bye = '{"id":2,"type":"result","stopped":true}'
        foreach ($case in @(
                @{ lines = $hello, $bye; code = 0; accepted = $true; expected = '"protocol": 2' }
                @{ lines = $hello, $bye; code = 3; accepted = $false; expected = 'exited with code 3' }
                @{ lines = , $hello; code = 0; accepted = $false; expected = 'did not answer both' }
                @{ lines = '{"id":1,"type":"error","protocol":2}', $bye; code = 0; accepted = $false; expected = 'did not answer both' }
                @{ lines = '{"id":1,"type":"result","protocol":1}', $bye; code = 0; accepted = $false; expected = 'speaks protocol 1' }
                @{ lines = @(); code = 0; accepted = $false; expected = 'no protocol output' })) {
            $replies = ($case.lines | ForEach-Object { "echo '$_'" }) -join "`n"
            Write-Text $child "#!/bin/sh`ncat > /dev/null`n$replies`nexit $($case.code)`n"
            & chmod +x $child
            $output = & $python.Source $probe $bundle 2 $bootstrap 2>&1 | Out-String
            Assert-That (($LASTEXITCODE -eq 0) -eq $case.accepted) "Wrong result for '$($case.expected)': $output"
            Assert-That $output.Contains($case.expected) "Expected '$($case.expected)', got: $output"
        }
    }
}

Write-Host "All $script:cases packaging script checks passed."
