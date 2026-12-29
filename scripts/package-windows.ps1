<#
.SYNOPSIS
    Builds and validates the two Windows desktop installers with Inno Setup.

.DESCRIPTION
    Packages the self-contained desktop publish with CPU and Vulkan transcription in win, and
    adds the CUDA transcription backend in win-cuda. Each channel carries its own llama-server
    drop and pinned bundled weights. The installer records its channel for in-app updates.

    Both installers are unsigned, install per user under %LOCALAPPDATA%\Programs, and leave user
    data in its separate directory. The CLI zip is produced by CI. The same Python archive that
    ships inside each installer is also copied beside them for CLI users.

.EXAMPLE
    $compiler = .\scripts\stage-inno-setup.ps1
    .\scripts\package-windows.ps1 -Version 1.0.0 -InnoSetupCompiler $compiler

.EXAMPLE
    .\scripts\package-windows.ps1 -Version 1.0.0 -Channels win -SkipVendor -SkipPublish
#>

[CmdletBinding()]
param(
    # The release version, for example 1.0.0 or 1.0.0-rc.1.
    [Parameter(Mandatory = $true)]
    [string] $Version,

    # Which flavours to build. 'win' is the default channel and carries cpu and vulkan; 'win-cuda'
    # adds the opt-in CUDA drop and is Windows-only to vendor.
    [ValidateSet('win', 'win-cuda')]
    [string[]] $Channels = @('win', 'win-cuda'),

    # Skip assembling the bundled Python. For iterating on packaging alone: the resulting installer
    # carries no interpreter, so speaker labelling and translation are both dead in it, and the
    # read-back below says so rather than letting it pass as a release.
    [switch] $SkipPython,

    # Also build and split the CUDA pack into release assets. Off by default and
    # deliberately so: it needs a CUDA venv or about 3 GB of pip downloads, produces
    # 2.8 GB on disk, and is an accelerator for one opt-in rather than part of the
    # product. `-CudaPackVenv` names an existing venv to copy out of, which is what
    # makes the step take a minute instead of twenty.
    [switch] $CudaPack,

    [string] $CudaPackVenv,

    # Where the publish and release assets land. Gitignored; nothing a build
    # produces belongs in the working tree.
    [string] $OutputDirectory,

    # Only win-x64 ships an installer. Upstream publishes no win-arm64 native, so an arm64 install
    # could not transcribe, and an installer that cannot do the product's one job is worse than no
    # installer. The arm64 publish stays a CI artefact.
    [ValidateSet('win-x64')]
    [string] $Runtime = 'win-x64',

    # Path to ISCC.exe. Defaults to the staged compiler, then ISCC.exe on PATH.
    [string] $InnoSetupCompiler,

    # Reuse whatever is in native/ instead of downloading and verifying it.
    [switch] $SkipVendor,

    # Reuse the publish already in the output directory.
    [switch] $SkipPublish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $repo 'src/Parakeet.App/Parakeet.App.csproj'

if (-not $IsWindows) { throw 'Packaging the Windows installers requires Inno Setup on Windows.' }
$number = '(?:0|[1-9][0-9]*)'
$identifier = "(?:$number|[0-9]*[A-Za-z-][0-9A-Za-z-]*)"
if ($Version -cnotmatch "\A$number\.$number\.$number(?:-$identifier(?:\.$identifier)*)?\z") {
    throw "Expected a release version such as 1.0.0 or 1.0.0-rc.1, got '$Version'."
}
$numericVersion = ($Version -split '-', 2)[0]
if ($numericVersion.Split('.') | Where-Object { $_.Length -gt 5 -or [int] $_ -gt 65535 }) {
    throw 'Each numeric version component must fit in a Windows version resource (0 through 65535).'
}
$Channels = @($Channels | ForEach-Object { $_.ToLowerInvariant() } | Select-Object -Unique)

if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repo 'packaging' }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
if ((Get-Item -LiteralPath $OutputDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "The packaging output must be a regular directory: $OutputDirectory"
}
$releaseDir = Join-Path $OutputDirectory 'releases'

# Which backend directories each channel is allowed to carry. This table is the whole difference
# between the two downloads, and the read-back at the end checks the package against it.
$backendsFor = @{
    'win'      = @('cpu', 'vulkan')
    'win-cuda' = @('cpu', 'vulkan', 'cuda')
}

# The second native stack: which llama-server drops each channel carries, under
# native/<rid>/llm/<backend>/. Three decisions, recorded in docs/V2-ASK-THE-TRANSCRIPT.md,
# docs/NATIVE-BINARIES.md and docs/PHASES.md rather than made here:
#
#   * No separate llm/cpu drop. Upstream builds these zips with GGML_BACKEND_DL, so every GPU
#     drop carries every per-ISA CPU variant beside its own backend DLL — the cpu drop is a
#     strict subset of either — and shipping both would be 40 MB of duplicate bytes. Whether the
#     server actually falls back to those CPU variants on a machine whose GPU driver is broken
#     is recorded as unmeasured in docs/UNPROVEN.md, not assumed here.
#   * win-cuda carries llm/cuda — decided by the maintainer on 2026-08-24, with the cost priced
#     first: on the 5080, CUDA buys 2.40x on the whole-transcript prefill (7.9 s against 19.1 s)
#     and ~9% on decode over the vulkan drop, for the CUDA pair's ~537 MB of archives against
#     vulkan's 34 MB. That puts a second CUDA runtime major (cudart-13.3) beside the ASR tier's
#     cudart-12.9, inside the llm/cuda directory, exactly the cost the decision accepted.
#   * win-cuda carries llm/cuda ALONE, not vulkan beside it. LlamaServerLocator takes the best
#     backend PRESENT — cuda before vulkan, no driver probe — and no product surface lets a user
#     pick the ask tier's backend, so a vulkan drop beside the cuda one would be 34 MB nothing
#     could ever run. The broken-driver fallback is the cuda drop's own CPU variants, the same
#     unproven-marker status as the default channel's.
$llmBackendsFor = @{
    'win'      = @('vulkan')
    'win-cuda' = @('cuda')
}

# Every backend name any channel can carry, which is what the prune below is allowed to delete.
#
# It used to delete any directory under native/<rid>/ that was not in the channel's list, on the
# assumption that backends were the only thing there. Three features broke that assumption without
# anyone noticing — tools/ (yt-dlp and Deno), ffmpeg/ and mpv/ are siblings of cpu/ and vulkan/ —
# and v1.0.0-rc.3 therefore shipped with links, video and transcript muxing silently absent, on a
# machine where all three had been vendored. Naming the backends means an unrecognised directory
# now survives instead of being deleted, which is the direction that fails safely.
$everyBackend = @('cpu', 'vulkan', 'cuda')

# The other three drops, what proves each is really there, and what has to travel beside it. The
# notices are not decoration: libmpv is GPLv2+, so its licence, mpv's copyright summary and the
# written offer are conditions of shipping the DLL at all.
$companionDrops = @(
    @{ Directory = 'tools';  Files = @('yt-dlp.exe', 'yt-dlp-LICENSE.txt', 'deno.exe', 'deno-LICENSE.txt')
       Feature = 'opening a link' }
    @{ Directory = 'ffmpeg'; Files = @('ffmpeg.exe', 'ffmpeg-LICENSE.txt')
       Feature = 'adding a transcript to a recording' }
    @{ Directory = 'mpv';    Files = @('libmpv-2.dll', 'vulkan-1.dll', 'VulkanRT-License.txt', 'Apache-License-2.0.txt', 'GPL-2.0.txt', 'mpv-Copyright.txt', 'mpv-WRITTEN-OFFER.txt')
       Feature = 'playing the picture rather than the sound alone' }
)

function Write-Step([string] $Text) { Write-Host "`n== $Text" -ForegroundColor Cyan }
function Write-Note([string] $Text) { Write-Host "   $Text" -ForegroundColor DarkGray }

function Remove-StagedDirectory([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }

    $directory = Get-Item -LiteralPath $Path -Force
    $outputRoot = [IO.Path]::TrimEndingDirectorySeparator($OutputDirectory)
    $rootPrefix = $outputRoot + [IO.Path]::DirectorySeparatorChar
    if (-not $directory.PSIsContainer -or
        -not $directory.FullName.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove a directory outside ${OutputDirectory}: $Path"
    }
    for ($parent = $directory; $parent.FullName -ine $outputRoot; $parent = $parent.Parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to remove a directory through a link: $($parent.FullName)"
        }
    }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}

# The path of a cached weight that is the one models.json pins, downloaded if it is not there yet. A
# cached copy with the wrong bytes is fetched again: kept, it would fail every later run as well.
function Resolve-BundledModel([object] $Entry, [string] $CacheDirectory) {
    $pinned = $Entry.sha256.ToUpperInvariant()
    $cached = Join-Path $CacheDirectory $Entry.fileName
    if (Test-Path -LiteralPath $cached -PathType Leaf) {
        if ((Get-Item -LiteralPath $cached).Length -eq $Entry.sizeBytes -and
            (Get-FileHash -LiteralPath $cached -Algorithm SHA256).Hash -eq $pinned) {
            Write-Note "$($Entry.fileName): cached"
            return $cached
        }
        Write-Note "$($Entry.fileName): the cached copy is not the pinned file, so it is downloaded again"
    }

    Write-Note ("$($Entry.fileName): downloading {0:N1} MB" -f ($Entry.sizeBytes / 1MB))
    $partial = "$cached.partial"
    $previous = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'   # Write-Progress costs more than the download
    try { Invoke-WebRequest -Uri $Entry.url -OutFile $partial }
    finally { $ProgressPreference = $previous }

    $size = (Get-Item -LiteralPath $partial).Length
    if ($size -ne $Entry.sizeBytes) {
        throw "$($Entry.fileName) is $size bytes and models.json pins $($Entry.sizeBytes). Refusing to " +
              "bundle a file that is not the pinned one."
    }
    $hash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
    if ($hash -ne $pinned) {
        throw "$($Entry.fileName) hashes to $hash and models.json pins $pinned. Refusing to bundle it."
    }
    Move-Item -LiteralPath $partial -Destination $cached -Force
    return $cached
}

Write-Step 'Identity'

$identity = & dotnet msbuild $appProject '-getProperty:InstallerPackageId,InstallerPackageTitle,AssemblyName' -nologo
if ($LASTEXITCODE -ne 0) { throw "Could not read the installer identity from $appProject." }
$properties = ($identity -join "`n" | ConvertFrom-Json).Properties
$packId = $properties.InstallerPackageId
$packTitle = $properties.InstallerPackageTitle
$mainExe = "$($properties.AssemblyName).exe"
if ($packId -cne 'UindosillDesktop' -or -not $packTitle -or -not $properties.AssemblyName) {
    throw "$appProject must set InstallerPackageId to the fixed Inno AppId UindosillDesktop and provide a title and assembly name."
}

Write-Note "package id  $packId    (installs to %LOCALAPPDATA%\Programs\$packId)"
Write-Note "title       $packTitle"
Write-Note "main exe    $mainExe"

# Read the user-data directory from the application, so this check holds if its name changes.
$userDataSource = Join-Path $repo 'src/Parakeet.Core/Models/UserDataPaths.cs'
$dataNameMatch = [regex]::Matches(
    (Get-Content -LiteralPath $userDataSource -Raw),
    'const\s+string\s+DirectoryName\s*=\s*"([^"]+)"')
if ($dataNameMatch.Count -ne 1) {
    throw "Expected exactly one user-data DirectoryName in $userDataSource."
}
$dataDirectoryName = $dataNameMatch[0].Groups[1].Value
if ($dataDirectoryName -in @('Programs', $packId)) {
    throw "The installer or legacy install directory overlaps %LOCALAPPDATA%\$dataDirectoryName, which holds user data."
}
Write-Note "checked: application files and %LOCALAPPDATA%\$dataDirectoryName have separate roots"

# Setup and Uninstall look for the mutex that a running copy holds. The application names it.
$identitySource = Join-Path $repo 'src/Parakeet.App/Services/PackagingIdentity.cs'
$mutexMatch = [regex]::Matches(
    (Get-Content -LiteralPath $identitySource -Raw),
    'string\s+AppMutexName\s*=>\s*\$@"([^"]+)"')
if ($mutexMatch.Count -ne 1) {
    throw "Expected exactly one AppMutexName in $identitySource."
}
$appMutexName = $mutexMatch[0].Groups[1].Value.Replace('{PackageId}', $packId)
if ($appMutexName -notmatch '^Local\\[A-Za-z0-9]+$') {
    throw "$identitySource gives the installer an unusable mutex name: $appMutexName"
}

# Which catalogue entries travel inside the installer, read out of the file that decides it rather
# than repeated here — the same rule as the data directory name above, for the same reason. The pins
# themselves stay in models.json: this list only says which of them ship, so there is exactly one
# copy of every digest and the installer verifies what the Models tab would have verified.
$bundledSource = Join-Path $repo 'src/Parakeet.App/Services/BundledModels.cs'
$bundledBlock = [regex]::Match(
    (Get-Content -LiteralPath $bundledSource -Raw),
    'BundledIds\s*=\s*\[(?<ids>[^\]]*)\]')
if (-not $bundledBlock.Success) {
    throw "Could not find the BundledIds array in $bundledSource. That array is what decides which " +
          "weights the installer carries; this cannot run without it."
}
$bundledModelIds = @([regex]::Matches($bundledBlock.Groups['ids'].Value, '"([^"]+)"') |
    ForEach-Object { $_.Groups[1].Value })

# The win-cuda channel bundles less — the maintainer's decision, 2026-08-24: with llm/cuda
# inside, the measured python-less package (1,976,256,205-byte Setup.exe) plus rc.3's observed
# Python delta (+369.3 MB) projected past GitHub's 2 GiB asset limit, and the diariser's weight
# is what gives. The list of what stays out lives beside BundledIds in BundledModels.cs, read
# the same way, so there is one copy of the decision and the suite can hold its arithmetic.
$excludedBlock = [regex]::Match(
    (Get-Content -LiteralPath $bundledSource -Raw),
    'NotInCudaChannelIds\s*=\s*\[(?<ids>[^\]]*)\]')
if (-not $excludedBlock.Success) {
    throw "Could not find the NotInCudaChannelIds array in $bundledSource. That array is what keeps " +
          "the win-cuda channel under the release asset limit; this cannot run without it."
}
$notInCudaIds = @([regex]::Matches($excludedBlock.Groups['ids'].Value, '"([^"]+)"') |
    ForEach-Object { $_.Groups[1].Value })
foreach ($id in $notInCudaIds) {
    if ($id -notin $bundledModelIds) {
        throw "NotInCudaChannelIds names '$id', which BundledIds does not carry — an exclusion of " +
              "nothing is a decision that quietly stopped applying. Fix BundledModels.cs."
    }
}
$bundledIdsFor = @{
    'win'      = $bundledModelIds
    'win-cuda' = @($bundledModelIds | Where-Object { $_ -notin $notInCudaIds })
}

$catalogue = Get-Content -LiteralPath (Join-Path $repo 'src/Parakeet.Core/Models/models.json') -Raw |
    ConvertFrom-Json

$brandIcon = Join-Path $repo 'brand/uindosill.ico'
if (-not (Test-Path -LiteralPath $brandIcon -PathType Leaf)) {
    throw "$brandIcon is missing. Run scripts/make-icon.ps1 to regenerate it."
}

Write-Step 'Tooling'

if (-not $InnoSetupCompiler) {
    $stagedCompiler = Join-Path $repo 'packaging/inno-setup/ISCC.exe'
    if (Test-Path -LiteralPath $stagedCompiler -PathType Leaf) {
        $InnoSetupCompiler = $stagedCompiler
    }
    else {
        $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue
        if ($command) { $InnoSetupCompiler = $command.Source }
    }
}
if (-not $InnoSetupCompiler -or -not (Test-Path -LiteralPath $InnoSetupCompiler -PathType Leaf)) {
    throw 'Run scripts/stage-inno-setup.ps1 or pass the path to ISCC.exe with -InnoSetupCompiler.'
}
$InnoSetupCompiler = (Resolve-Path -LiteralPath $InnoSetupCompiler).Path
$installerScript = Join-Path $repo 'build/uindosill.iss'
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
Write-Note "Inno Setup compiler: $InnoSetupCompiler"

$failures = @()

# ---- The bundled Python, assembled once and shipped as one file. --------------------------------
#
# **Decision of 2026-09-07, and it is a measurement rather than a preference.** Until rc.15 the
# bundle went into each channel's publish as a loose directory, which is what Velopack then shipped:
# 55,256 files out of the package's 55,342 entries. An rc.14 to rc.15 update on the maintainer's
# desktop — three C# files of settings-page wording — took 10m 05s, of which the download was three
# seconds. The rest was file count, paid four times over: written into the delta-rebuilt package,
# read back out of it, extracted into the install directory, then deleted from a temporary tree.
# One sampled 8-second window showed 929,418 filesystem metadata operations against zero bytes of
# read or write. The 2.0 GB of CUDA and Vulkan natives beside it is 55 files and cost nothing
# measurable, which is what proves this was never about size.
#
# So the publish carries `python-bundle.zip` and `python-bundle.json`, and the application unpacks
# the archive once into the user data directory — outside the install tree, so every later update
# leaves it alone. See `PythonBundleInstaller`.
#
# Assembled and zipped **once for all channels** rather than per channel: both channels carry the
# same CPU bundle (the CUDA pack is a separate download and has never been in here), and the
# release asset below was already taking whichever channel's copy it found first, which only made
# sense because they are identical.
# **The staging directory's leaf name must be `python`, and that is load-bearing rather than
# tidiness.** `ZipFile.CreateFromDirectory(..., includeBaseDirectory: $true)` names the archive's
# root after the directory it is given, and the root has to be `python/` — it is what a hand-unpack
# into `%LOCALAPPDATA%\Uindosill` produces and the subdirectory `PythonBundleInstaller` moves into
# place. Staging straight into `packaging/python-bundle` produced a `python-bundle/` root and the
# read-back below caught it on the first real run; hence the nested layout.
$bundleStagingRoot = Join-Path $OutputDirectory 'python-bundle'
$bundleStagingDir = Join-Path $bundleStagingRoot 'python'
$bundleArchive = Join-Path $OutputDirectory 'python-bundle.zip'
$bundleManifest = Join-Path $OutputDirectory 'python-bundle.json'
$bundleAssembled = $false

foreach ($channel in $Channels) {
    $backends = $backendsFor[$channel]
    $channelRoot = Join-Path $OutputDirectory $channel
    $publishDir = Join-Path $channelRoot 'publish'

    Write-Step "Channel '$channel' — backends: $($backends -join ', ')"

    if ($SkipPublish -and -not $SkipVendor) {
        # Vendoring writes into native/, and it is the BUILD that copies native/ into a publish. With
        # the publish skipped, a freshly vendored drop — a bumped pin, say — would be downloaded,
        # verified, and then not packaged, while every step reported success and the package carried
        # the old binaries.
        Write-Note 'not vendoring: -SkipPublish reuses an existing publish, which a new drop would not reach'
    }
    elseif (-not $SkipVendor) {
        # The same scripts a developer runs and CI runs: pinned archives, byte count and SHA-256
        # checked against docs/NATIVE-BINARIES.md before anything is unpacked.
        & (Join-Path $PSScriptRoot 'vendor-natives.ps1') -Backends $backends

        # The other two, which nothing used to call from here. That was half of why rc.3 shipped
        # without links, video or muxing: CI ran this script and this script vendored the decoder
        # alone, so the release path had no way to produce a drop it then went on to prune anyway.
        # They are cheap when the binaries are already on disk — each verifies a digest and returns.
        & (Join-Path $PSScriptRoot 'vendor-tools.ps1')
        & (Join-Path $PSScriptRoot 'vendor-mpv.ps1')

        # And the second stack, under the same rules: pinned archives, digests checked against
        # docs/NATIVE-BINARIES.md, the MIT text written beside the binaries.
        & (Join-Path $PSScriptRoot 'vendor-llm-natives.ps1') -Backends $llmBackendsFor[$channel]
    }

    if (-not $SkipPublish) {
        Remove-StagedDirectory $publishDir

        & dotnet publish (Join-Path $repo 'src/Parakeet.App') `
            --configuration Release -r $Runtime -o $publishDir --nologo "-p:Version=$Version"
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for channel '$channel'." }
    }

    if (-not (Test-Path -LiteralPath $publishDir)) {
        throw "$publishDir is not there. Drop -SkipPublish."
    }

    # Self-contained, not framework-dependent. Eleven files means a lost --self-contained; see
    # Directory.Build.targets and docs/GOTCHAS.md gotcha 9. Checked here as well as in CI, because
    # this is the output a user actually receives.
    # Both of the old signals went away when single-file was turned on: hostfxr.dll is inside the
    # executable now, and the publish is around 34 files rather than 200. What still separates a
    # self-contained build from a framework-dependent one is the size of the executable itself — the
    # runtime is either in there or it is not, and that is about 98 MB of difference.
    $publishedFiles = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File)
    $mainExePath = Join-Path $publishDir $mainExe
    if (-not (Test-Path -LiteralPath $mainExePath)) {
        throw "$publishDir has no $mainExe. Publishing produced something this cannot package."
    }

    # A reused publish must carry the requested version as well.
    $productVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($mainExePath).ProductVersion
    $publishedVersion = ($productVersion -split '\+')[0]
    if ($publishedVersion -cne $Version) {
        throw "$mainExe reports version '$productVersion', but this package is $Version. Republish with -p:Version=$Version."
    }

    $mainExeBytes = (Get-Item -LiteralPath $mainExePath).Length
    if ($mainExeBytes -lt 50MB) {
        throw "$mainExe is $('{0:N0}' -f $mainExeBytes) bytes, which is a framework-dependent " +
              "single-file build: it would need the exact .NET runtime present on every machine. " +
              "A RuntimeIdentifier does not imply SelfContained on .NET 8+; see Directory.Build.targets."
    }
    Write-Note ("publish: {0} files, {1:N0} MB executable, self-contained and single-file" -f `
        $publishedFiles.Count, ($mainExeBytes / 1MB))

    # The bundled Python, which is where two of this product's three models actually run. It is
    # assembled outside the publish and enters it as `python-bundle.zip` — see the block above the
    # channel loop for why, which is a measured 10m 05s update that moved three files.
    #
    # Assembled after the publish on purpose. `dotnet publish` clears its output directory, so an
    # archive copied in first would be deleted by the very next run with -SkipPython.
    $bundleDir = $bundleStagingDir
    if ($SkipPython) {
        foreach ($name in @('python-bundle.zip', 'python-bundle.json')) {
            $staleBundle = Join-Path $publishDir $name
            if (Test-Path -LiteralPath $staleBundle -PathType Leaf) {
                Remove-Item -LiteralPath $staleBundle -Force
            }
        }
        Write-Note 'not bundling Python: -SkipPython — speaker labelling and translation will be dead in this build'
    }
    elseif (-not $bundleAssembled) {
        # Never reused between runs. The staging directory is outside the publish now, so nothing
        # else clears it, and a bundle left over from a previous version would ship silently.
        Remove-StagedDirectory $bundleStagingRoot

        & (Join-Path $PSScriptRoot 'bundle-python.ps1') -Destination $bundleStagingDir
        if ($LASTEXITCODE -ne 0) { throw "Assembling the bundled Python failed for channel '$channel'." }
    }
    else {
        Write-Note "python bundle: reusing the one assembled for the first channel"
    }

    # The build copies whatever is in native/ into the output, so a machine that has vendored CUDA
    # produces a CUDA-carrying publish for every channel. The channel is what decides which survives
    # into the package, and dropping the rest here — before packing, on disk, where it can be listed
    # — is checkable in a way an --exclude regex is not.
    $nativeRoot = Join-Path $publishDir "native/$Runtime"
    $asrFolders = @('asr')
    if ($backends -contains 'cuda') { $asrFolders += 'asr-cuda' }
    if (Test-Path -LiteralPath $nativeRoot) {
        foreach ($present in Get-ChildItem -LiteralPath $nativeRoot -Directory -Force) {
            # Only a backend this channel does not promise. Anything else under native/<rid>/ is a
            # drop every channel carries — or something added later that this script has never
            # heard of, which is not a reason to delete it. See $everyBackend.
            if ($present.Name -in ($everyBackend + 'asr-cuda') -and $present.Name -notin $asrFolders) {
                Write-Note "dropping native/$Runtime/$($present.Name) — not in channel '$channel'"
                Remove-StagedDirectory $present.FullName
            }
        }
    }

    foreach ($backend in $asrFolders) {
        $files = @('transcribe.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'LICENSE',
                   'ggml-LICENSE.txt', 'miniz-LICENSE.txt', 'silero_vad-LICENSE.txt')
        if ($backend -eq 'asr-cuda') {
            $files += 'ggml-cuda.dll', 'ggml-cpu.dll', 'cublas64_12.dll', 'cublasLt64_12.dll',
                      'cudart64_12.dll', 'cublas-LICENSE.txt', 'cudart-LICENSE.txt'
        }
        else { $files += 'ggml-cpu-x64.dll' }
        foreach ($file in $files) {
            $path = Join-Path $nativeRoot "$backend/$file"
            if ((-not (Test-Path -LiteralPath $path)) -or ((Get-Item -LiteralPath $path).Length -eq 0)) {
                throw "native/$Runtime/$backend/$file is missing or empty in the publish. Vendor the " +
                      "'$backend' backend first, and remember the build is what copies native/ into the output."
            }
        }
    }

    # The second stack's prune and presence check, on the same terms as the first's. A developer
    # machine that has vendored llm/cpu for its own tests produces a publish carrying it, and the
    # channel is what decides which drops survive — the prune only ever touches names it knows,
    # the direction that fails safely.
    $llmBackends = $llmBackendsFor[$channel]
    $llmRoot = Join-Path $nativeRoot 'llm'
    if (Test-Path -LiteralPath $llmRoot) {
        foreach ($present in Get-ChildItem -LiteralPath $llmRoot -Directory -Force) {
            if ($present.Name -in $everyBackend -and $present.Name -notin $llmBackends) {
                Write-Note "dropping native/$Runtime/llm/$($present.Name) — not in channel '$channel'"
                Remove-StagedDirectory $present.FullName
            }
        }
    }

    foreach ($backend in $llmBackends) {
        foreach ($file in @('llama-server.exe', 'LICENSE')) {
            $path = Join-Path $llmRoot "$backend/$file"
            if ((-not (Test-Path -LiteralPath $path)) -or ((Get-Item -LiteralPath $path).Length -eq 0)) {
                throw "native/$Runtime/llm/$backend/$file is missing or empty in the publish, so this " +
                      "package would ship an Ask panel whose engine is never available. Run " +
                      "scripts/vendor-llm-natives.ps1 — and remember the build is what copies native/ " +
                      "into the output, so vendoring after a publish needs another one."
            }
        }
    }
    Write-Note "ask engine: llm/$($llmBackends -join ', llm/') present with the MIT text beside it"

    # The three drops that are not backends, checked the same way and for a better reason: every one
    # of them is a whole feature of the application, and the application degrades politely when one
    # is absent — a link box that refuses, sound without picture, a transcript that will not go into
    # the file. Politeness is why nothing shouted when v1.0.0-rc.3 shipped without all three. A
    # release that quietly drops a feature is worse than one that fails to build, so this throws.
    foreach ($drop in $companionDrops) {
        foreach ($file in $drop.Files) {
            $path = Join-Path $nativeRoot "$($drop.Directory)/$file"
            if ((-not (Test-Path -LiteralPath $path)) -or ((Get-Item -LiteralPath $path).Length -eq 0)) {
                throw "native/$Runtime/$($drop.Directory)/$file is missing or empty in the publish, so " +
                      "this package would ship without $($drop.Feature). Run scripts/vendor-tools.ps1 and " +
                      "scripts/vendor-mpv.ps1 — and remember the build is what copies native/ into the " +
                      "output, so vendoring after a publish needs another one."
            }
        }
    }
    Write-Note "companions: $(($companionDrops.Directory) -join ', ') present with their notices"

    # The weights the installer carries, into <app>/models where BundledModels looks.
    #
    # The line between bundled and downloaded is a GitHub release asset limit of 2 GiB rather than
    # a principle: the recogniser is 1.34 GiB and the translator 1.34 GiB, so either one puts the
    # CUDA channel over it, and since llm/cuda the speaker labeller does too — $bundledIdsFor above
    # holds that decision. Bundling what fits is what makes the opt-ins live on a fresh install
    # instead of dead until somebody visits a tab.
    #
    # Every file is verified against the digest models.json already pins, before it is copied — the
    # same check ModelInstaller performs on a download, because a weight nobody hashed is a weight
    # that ships wrong once and is blamed on the model.
    $bundledDir = Join-Path $publishDir 'models'
    New-Item -ItemType Directory -Force -Path $bundledDir | Out-Null

    # Cached beside the publish so packing the second channel does not download the same file again,
    # and so an interrupted run resumes cheaply. packaging/ is gitignored in its entirety.
    $cacheDir = Join-Path $OutputDirectory 'model-cache'
    New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null

    foreach ($id in $bundledIdsFor[$channel]) {
        # Not $matches: that is PowerShell's own automatic variable, written by every -match in this
        # script, and assigning to it is how a regex two hundred lines away starts returning surprises.
        $found = @($catalogue.models | Where-Object { $_.id -eq $id })
        if ($found.Count -ne 1) {
            throw "models.json holds $($found.Count) entries with id '$id', and BundledModels.cs says " +
                  "the installer carries it. One of the two files is wrong."
        }
        $entry = $found[0]

        if ($entry.PSObject.Properties.Name -notcontains 'fileName') {
            throw "'$id' is a multi-file catalogue entry. The installer carries single-file entries only; " +
                  "BundledModels.PathFor answers null for the others, so bundling this one would ship a " +
                  "file nothing reads."
        }

        $cached = Resolve-BundledModel $entry $cacheDir
        Copy-Item -LiteralPath $cached -Destination (Join-Path $bundledDir $entry.fileName) -Force
        Write-Note ("$($entry.fileName): {0:N1} MB, sha256 matches the catalogue" -f ($entry.sizeBytes / 1MB))
    }

    # The notices that must be on disk before anything is packed. ONNX Runtime is MIT and has to
    # travel with its notice; Silero VAD is MIT with a notice of its own; and the LGPL written offer
    # discharges what libsndfile leaves. They arrive through the build (Licences.targets and the
    # NuGet package's own RID assets), which is exactly why they are checked here: a build that
    # silently stopped copying them would produce a package that looks complete.
    #
    # The NVIDIA Open Model License copy was a fourth entry until 2026-08-27 and left with the
    # speaker weights it covered; nothing in this product is under that Agreement now.
    foreach ($required in @(
        # The NVIDIA Open Model License copy left this list on 2026-08-27 with the Sortformer
        # weights it covered — §3.1 wanted a copy rather than a link, and there is no longer a model
        # under that Agreement to want one. `attic/sortformer/` holds the text.
        'licences/onnxruntime-LICENSE.txt',
        'licences/onnxruntime-ThirdPartyNotices.txt',
        'licences/silero-vad-LICENSE.txt',
        # The LGPL written offer, added 2026-08-26. Two libraries inside the bundled Python are
        # LGPL-2.1 and one of them -- libsoxr, inside `soxr/soxr_ext.pyd` -- is statically linked,
        # which closes section 6(b) and leaves the 6(c) offer as what discharges it. A publish
        # without this file is a distribution of LGPL binaries with none of 6(a)-(e) done.
        'licences/LGPL-WRITTEN-OFFER.txt')) {
        $path = Join-Path $publishDir $required
        if ((-not (Test-Path -LiteralPath $path)) -or ((Get-Item -LiteralPath $path).Length -eq 0)) {
            throw "$required is missing or empty in the publish. 'uindosill notice' prints the path to each " +
                  "of these, so a publish without one prints a promise it does not keep. " +
                  "ONNX Runtime is MIT and redistributed twice — inside the Python bundle since " +
                  "2026-08-21 and beside the .NET assemblies again since 2026-08-23 for speech detection — and the " +
                  "Silero VAD graph is MIT with a notice of its own, so all of these are owed. See docs/LICENSING.md."
        }
    }

    # ONNX Runtime ships twice since 2026-08-23: the bundled Python carries the onnxruntime-webgpu
    # wheel for the translator — the diariser was its other consumer until 2026-08-27 and is torch
    # now — and `onnxruntime.dll` is beside the managed
    # assemblies again for the speech-detection graph, which runs in process. Both copies' notices
    # come from `licences/` and are asserted above — one obligation, two binaries.
    #
    # **The committed notices are 1.29.0's and the bundle ships onnxruntime-webgpu 1.27.0.** Two
    # versions, one ThirdPartyNotices.txt; docs/LICENSING.md is where that is reconciled or recorded
    # as a gap, and this comment exists so the next person to read this file knows it is one.
    if (-not $SkipPython) {
        foreach ($required in @(
            'python.exe',
            'uindosill_engines/serve.py',
            # No diariser reference: the engine that had one is in `attic/sortformer/`, and the
            # pipeline that replaced it is torch on both stages with no ONNX path to check against.
            # See bundle-python.ps1's list, where the same three names left together.
            'uindosill_engines/translator/parity-reference.json',
            # And the Japanese translator's, since 2026-09-04: one fixture per checkpoint, each the
            # only thing that says a provider reproduces the CPU on that checkpoint.
            'uindosill_engines/translator/parity-reference.fugumt-ja-en.json',
            'Lib/site-packages/onnxruntime')) {
            $path = Join-Path $bundleDir $required
            if (-not (Test-Path -LiteralPath $path)) {
                throw "python/$required is missing from the assembled bundle. Two of this product's models run in " +
                      "that bundle, and the translator's parity reference is what stands between a user and a " +
                      "silently wrong execution provider."
            }
        }

        $bundleSize = (Get-ChildItem -LiteralPath $bundleDir -Recurse -File |
            Measure-Object -Property Length -Sum).Sum
        Write-Note ("python bundle: {0:N2} GB" -f ($bundleSize / 1GB))

        if (-not $bundleAssembled) {
            # **One archive, built once, serving both purposes.** The installer's copy and the
            # separate command-line download below used to be two zips of the same tree; they are
            # now the same file, so there is one thing to verify and one thing that can be wrong.
            # `includeBaseDirectory` is what puts `python/` at the root — the whole of the
            # hand-unpack instruction, and the subdirectory `PythonBundleInstaller` moves into
            # place after staging.
            if (Test-Path -LiteralPath $bundleArchive) {
                Remove-Item -LiteralPath $bundleArchive -Force
            }

            [System.IO.Compression.ZipFile]::CreateFromDirectory(
                $bundleDir, $bundleArchive, [System.IO.Compression.CompressionLevel]::Optimal, $true)

            # Read back, for the reason every other artefact here is read back: a zip that assembles
            # is not a zip that carries what it promises. Files only — a directory entry has an
            # empty Name — so that the count here is the count the unpack's progress bar counts up
            # to, and a bar that stops at 55,000 of 55,342 looks like a hang.
            $zip = [System.IO.Compression.ZipFile]::OpenRead($bundleArchive)
            try {
                $files = @($zip.Entries | Where-Object { $_.Name.Length -gt 0 })
                $entryCount = $files.Count

                # **`[long]` is load-bearing.** `Measure-Object -Sum` returns a Double, and
                # `ConvertTo-Json` renders a Double as `1397504487.0` — which
                # `System.Text.Json` refuses to read into the manifest's `long`, throwing rather
                # than truncating. `PythonRuntime.TryReadArchiveManifest` catches that and returns
                # null, so the bundle would simply never be found and both opt-ins would be dead on
                # every installed copy. Caught 2026-09-07 by deserialising a real packed manifest,
                # not by reading this code.
                $unpackedBytes = [long](($files | Measure-Object -Property Length -Sum).Sum)
                $names = @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
            }
            finally { $zip.Dispose() }

            # `python.exe` spelled out because this script builds Windows packages and nothing else;
            # `PythonRuntime.ExecutableName` is the platform-shaped answer and this is its win-x64
            # value. The same literal was here before this change, one block further down.
            if ('python/python.exe' -notin $names) {
                throw 'python-bundle.zip has no python/python.exe at its root, so neither the ' +
                      "installer's unpack nor a hand-unpack would produce a bundle anything can find."
            }

            if (-not ($names | Where-Object {
                        $_.StartsWith('python/uindosill_engines/', [StringComparison]::Ordinal) })) {
                throw 'python-bundle.zip carries no uindosill_engines package — half a bundle, ' +
                      'which would fail on a user machine rather than here.'
            }

            $archiveBytes = (Get-Item -LiteralPath $bundleArchive).Length
            $digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $bundleArchive).Hash.ToLowerInvariant()

            # What `PythonRuntime.TryReadArchiveManifest` reads. The digest names the directory the
            # archive unpacks to, and that is the whole mechanism by which an update which does not
            # change the bundle costs nothing: the directory is already there, and nothing runs.
            [ordered]@{
                id            = $digest
                archiveBytes  = $archiveBytes
                unpackedBytes = $unpackedBytes
                entries       = $entryCount
            } | ConvertTo-Json | Set-Content -LiteralPath $bundleManifest -Encoding utf8

            # Read back, like every other artefact here — and specifically as text, because the
            # failure this catches is a *rendering* one. A field that reads `1397504487.0` parses
            # in PowerShell and in every JSON viewer, and is rejected by the strongly typed reader
            # on the other end; the only place the two ends meet is this file's bytes.
            $manifestText = Get-Content -LiteralPath $bundleManifest -Raw
            foreach ($field in @('archiveBytes', 'unpackedBytes', 'entries')) {
                if ($manifestText -notmatch "`"$field`"\s*:\s*\d+\s*[,}]") {
                    throw "python-bundle.json renders '$field' as something other than a plain " +
                          "integer. System.Text.Json reads these into long and int and throws on a " +
                          "decimal point, and PythonRuntime treats a manifest it cannot read as no " +
                          "manifest at all — so the bundle would never be found on an installed " +
                          "copy. What was written:`n$manifestText"
                }
            }

            Write-Note ("python archive: {0:N0} bytes, {1:N0} files, id {2}…" -f `
                $archiveBytes, $entryCount, $digest.Substring(0, 12))
            $bundleAssembled = $true
        }

        Copy-Item -LiteralPath $bundleArchive `
            -Destination (Join-Path $publishDir 'python-bundle.zip') -Force
        Copy-Item -LiteralPath $bundleManifest `
            -Destination (Join-Path $publishDir 'python-bundle.json') -Force
    }

    # The publish is the exact input to Inno Setup. Verify the channel exclusions before compiling.
    $llmInside = @(Get-ChildItem -LiteralPath $llmRoot -Directory -Force | Select-Object -ExpandProperty Name)
    $unexpectedLlm = @($llmInside | Where-Object { $_ -notin $llmBackends })
    if ($unexpectedLlm) {
        throw "Channel '$channel' would ship unexpected llama-server backends: $($unexpectedLlm -join ', ')."
    }
    foreach ($model in $catalogue.models) {
        if ($model.id -in $bundledModelIds -and $model.id -notin $bundledIdsFor[$channel] -and
            (Test-Path -LiteralPath (Join-Path $bundledDir $model.fileName))) {
            throw "Channel '$channel' excludes $($model.fileName), but the publish contains it."
        }
    }

    $channelMarker = Join-Path $publishDir 'install-channel.txt'
    $inventoryPath = Join-Path $publishDir 'install-files.txt'
    $paths = @(
        Get-ChildItem -LiteralPath $publishDir -Recurse -Force |
            ForEach-Object {
                if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "A linked path cannot enter the installer payload: $($_.FullName)"
                }
                if (-not $_.PSIsContainer) { [IO.Path]::GetRelativePath($publishDir, $_.FullName) }
            } | Where-Object { $_ -notin @('install-channel.txt', 'install-files.txt') }
        'install-channel.txt'
        'install-files.txt'
    )
    Set-Content -LiteralPath $channelMarker -Value $channel -Encoding ascii
    $paths | Sort-Object | Set-Content -LiteralPath $inventoryPath -Encoding utf8

    # The installer script compiles these names into its own code as quoted strings.
    $unusableNames = @($paths | Where-Object { $_ -notmatch '^[\x20-\x7E]+$' -or $_ -match "['{]" })
    if ($unusableNames) {
        throw "The installer cannot list these payload files: $($unusableNames -join ', ')."
    }
    # Setup unpacks a full copy beside the installed one, and a silent Setup checks no disk space.
    $payloadBytes = (Get-ChildItem -LiteralPath $publishDir -Recurse -File -Force |
            Measure-Object -Property Length -Sum).Sum

    Write-Step "Packing '$channel' $Version"
    $installerBase = "$packId-$channel-Setup"
    $stagingDir = Join-Path $channelRoot 'installer'
    New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null
    $stagedInstaller = Join-Path $stagingDir "$installerBase.exe"
    if (Test-Path -LiteralPath $stagedInstaller -PathType Leaf) {
        Remove-Item -LiteralPath $stagedInstaller -Force
    }

    $compilerArgs = @(
        '/Qp'
        "/O$stagingDir"
        "/F$installerBase"
        "/DPackageId=$packId"
        "/DPackageTitle=$packTitle"
        "/DMainExe=$mainExe"
        "/DProductVersion=$Version"
        "/DNumericVersion=$numericVersion"
        "/DBrandIcon=$brandIcon"
        "/DPublishDir=$publishDir"
        "/DAppMutexName=$appMutexName"
        "/DPayloadBytes=$([long] $payloadBytes)"
        $installerScript
    )
    & $InnoSetupCompiler @compilerArgs
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $stagedInstaller -PathType Leaf)) {
        throw "Inno Setup did not produce an installer for channel '$channel'."
    }

    $size = (Get-Item -LiteralPath $stagedInstaller).Length
    if ($size -eq 0 -or $size -ge 2GB) {
        throw "$installerBase.exe is $size bytes. Release assets must be nonempty and under 2 GiB."
    }
    $installerVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($stagedInstaller).ProductVersion.TrimEnd()
    if ($installerVersion -cne $Version) {
        throw "$installerBase.exe reports version '$installerVersion', but this package is $Version."
    }
    Move-Item -LiteralPath $stagedInstaller -Destination $releaseDir -Force
    Write-Host ("     {0,-54} {1,13:N0} bytes" -f "$installerBase.exe", $size)
}

Write-Step 'Packing the bundled Python as its own download'

# Decision of 2026-08-21: the CLI zip carries no interpreter, so the bundle is a third download
# rather than 1.2 GB charged to every command-line user for two opt-ins most will never run.
#
# **The zip carries `python/` at its root, and that is the whole of the install instruction.**
# `PythonRuntime` looks under `%LOCALAPPDATA%\Uindosill` — the directory the weights already live
# in — so unpacking this there is all a CLI user does, with nothing to configure and no variable to
# set. `includeBaseDirectory` is what puts that root in, and it is the difference between an unpack
# that works and one that scatters an interpreter across a user's data directory.
#
# **Since 2026-09-07 this is a copy rather than a second zip of the same tree.** The installer now
# carries the identical archive — that change is why an update stopped costing ten minutes — so
# building it twice would mean two artefacts that can disagree, and the one a user hand-unpacks
# would be the one nobody checked against an install. The checks below therefore run over the file
# the installer ships, which is the point.
$bundleZip = Join-Path $releaseDir 'uindosill-python-win-x64.zip'

# `$bundleAssembled` rather than the file's existence: `packaging/` is not cleaned between runs, so
# an archive left by a previous build sits at that path and a `-SkipPython` run would publish it —
# a stale bundle, in a release whose installers deliberately carry none.
if (-not $bundleAssembled) {
    if (Test-Path -LiteralPath $bundleZip -PathType Leaf) {
        Remove-Item -LiteralPath $bundleZip -Force
    }
    Write-Note 'no bundled Python was assembled, so no bundle download was packed (-SkipPython)'
}
else {
    Copy-Item -LiteralPath $bundleArchive -Destination $bundleZip -Force

    # Read back for the same reason every other artefact here is: a zip that assembles is not a zip
    # that carries what it promises, and the failure mode this catches — an interpreter with no
    # engines beside it — is exactly what `PythonRuntime` calls half a bundle.
    $zip = [System.IO.Compression.ZipFile]::OpenRead($bundleZip)
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })

        if ('python/python.exe' -notin $names) {
            $failures += 'the bundle download has no python/python.exe at its root, so unpacking it ' +
                         'into the user data directory would not produce a bundle anything can find.'
        }

        if (-not ($names | Where-Object { $_.StartsWith('python/uindosill_engines/', [StringComparison]::Ordinal) })) {
            $failures += 'the bundle download carries no uindosill_engines package — half a bundle, ' +
                         'which fails on a user machine rather than here.'
        }

        $size = (Get-Item -LiteralPath $bundleZip).Length
        if ($size -eq 0 -or $size -ge 2GB) {
            $failures += "The Python zip is $size bytes. Release assets must be nonempty and under 2 GiB."
        }
        Write-Host ("     {0,-54} {1,13:N0} bytes" -f 'uindosill-python-win-x64.zip', $size)
        Write-Host "     $($names.Count) entries, the same archive the installer carries"
    }
    finally { $zip.Dispose() }
}

# ---- The CUDA pack, when asked for. -------------------------------------------------------------
#
# **Not part of a normal release, and the switch is the decision.** The pack is 2.8 GB unpacked and
# 1.83 GB compressed; building it needs either a CUDA venv on this machine or about 3 GB of wheel
# downloads. It accelerates one opt-in on one vendor's hardware, so it is built when somebody asks
# for it rather than on every release.
#
# **The parts go beside the other release files and the whole zip does not.** 1,961,716,087 bytes
# clears GitHub's 2 GiB asset limit by 177 MB, which is the kind of margin that stops being one
# after a torch point release -- and parts give a 1.8 GB download somewhere to resume from. The
# manifest is copied out beside them because `src/Parakeet.Engine.Python/cuda-pack.json` is filled
# in from it by hand, and the digests have to be read off the thing that was actually uploaded.
if ($CudaPack) {
    Write-Host ''
    Write-Note 'building the CUDA pack (this is the slow one)'

    $packStaging = Join-Path $OutputDirectory 'python-cuda'
    $packArgs = @{ Destination = $packStaging; Package = $true
                   PackageDirectory = (Join-Path $OutputDirectory 'releases') }
    if ($CudaPackVenv) { $packArgs['FromVenv'] = $CudaPackVenv }

    & (Join-Path $PSScriptRoot 'bundle-python-cuda.ps1') @packArgs
    if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) {
        throw 'bundle-python-cuda.ps1 failed; no CUDA pack assets were produced.'
    }

    # Read back, on the same terms as every other artefact here: the parts must exist, add up to
    # the manifest's archive size, and each be under the asset limit that made them parts at all.
    $packManifestPath = Join-Path (Join-Path $OutputDirectory 'releases') 'manifest.json'
    if (-not (Test-Path -LiteralPath $packManifestPath)) {
        $failures += 'the CUDA pack produced no manifest.json, so its digests cannot be pinned.'
    }
    else {
        $packManifest = Get-Content -LiteralPath $packManifestPath -Raw | ConvertFrom-Json
        $total = 0L
        foreach ($part in $packManifest.parts) {
            $partPath = Join-Path (Join-Path $OutputDirectory 'releases') $part.fileName
            if (-not (Test-Path -LiteralPath $partPath)) {
                $failures += "the CUDA pack manifest names $($part.fileName), which was not produced."
                continue
            }
            $actual = (Get-Item -LiteralPath $partPath).Length
            if ($actual -ne $part.sizeBytes) {
                $failures += "CUDA pack part $($part.fileName) is $actual bytes and its manifest says $($part.sizeBytes)."
            }
            if ($actual -ge 2GB) {
                $failures += "CUDA pack part $($part.fileName) is $actual bytes, at or over the 2 GiB asset limit."
            }
            $total += $actual
            Write-Host ("     {0,-54} {1,13:N0} bytes" -f $part.fileName, $actual)
        }
        if ($total -ne $packManifest.archiveBytes) {
            $failures += "the CUDA pack parts total $total bytes and the manifest claims an archive of $($packManifest.archiveBytes)."
        }
        Write-Host ("     {0,-54} {1,13:N0} bytes" -f 'manifest.json', (Get-Item -LiteralPath $packManifestPath).Length)
        Write-Host "     torch $($packManifest.torchVersion); pin these digests into src/Parakeet.Engine.Python/cuda-pack.json"
    }
}

if ($failures) {
    Write-Host ''
    foreach ($failure in $failures) { Write-Host "   $failure" -ForegroundColor Red }
    throw "The packages were built, but do not contain what they promise ($($failures.Count) problem(s))."
}

Write-Host ''
Write-Host "   Release files are in $(Join-Path $OutputDirectory 'releases')." -ForegroundColor Green
Write-Host '   Nothing here is signed: every user will see SmartScreen name an unknown publisher.' -ForegroundColor DarkGray
Write-Host ''
