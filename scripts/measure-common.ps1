function Get-Pinned {
    param([string] $Url, [string] $Destination, $Pin, [string] $What, [switch] $SkipVerify)

    if (Test-Path -LiteralPath $Destination) {
        if ($SkipVerify) { return }
    }
    else {
        Write-Host ("  fetching {0}" -f $What)
        $temporary = "$Destination.partial"
        Invoke-WebRequest -Uri $Url -OutFile $temporary -UseBasicParsing | Out-Null
        Move-Item -LiteralPath $temporary -Destination $Destination -Force
    }

    $item = Get-Item -LiteralPath $Destination
    $digest = (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($item.Length -ne [long] $Pin.bytes -or $digest -ne $Pin.sha256) {
        $aside = "$Destination.bad"
        Move-Item -LiteralPath $Destination -Destination $aside -Force
        throw ("{0} does not match the manifest: {1:N0} bytes / {2} against pinned {3:N0} / {4}. Moved to {5}." -f
            $What, $item.Length, $digest, [long] $Pin.bytes, $Pin.sha256, $aside)
    }
}

# Named hardware, never a machine name: these summaries get pasted into a public document.
function Get-MeasurementMachine {
    $machine = [ordered]@{
        os     = [Environment]::OSVersion.VersionString
        cpu    = $null
        gpu    = @()
        driver = $null
    }
    try {
        $machine.cpu = (Get-CimInstance Win32_Processor -ErrorAction Stop | Select-Object -First 1).Name.Trim()
        $machine.gpu = @(Get-CimInstance Win32_VideoController -ErrorAction Stop | ForEach-Object { $_.Name })
        if (Get-Command nvidia-smi -ErrorAction SilentlyContinue) {
            $machine.driver = (& nvidia-smi --query-gpu=driver_version --format=csv,noheader 2>&1 | Select-Object -First 1).ToString().Trim()
        }
        if (-not $machine.driver) {
            $machine.driver = (Get-CimInstance Win32_VideoController -ErrorAction Stop | Select-Object -First 1).DriverVersion
        }
    }
    catch {
        # Not Windows, or CIM unavailable: the block stays partly empty rather than the run failing.
    }
    return $machine
}

function Get-MeasurementRevision([string] $Repo) {
    $revision = [ordered]@{ commit = $null; dirty = $null }
    try {
        if (Get-Command git -ErrorAction SilentlyContinue) {
            $head = @(& git -C $repo rev-parse HEAD 2>$null) | Select-Object -First 1
            if ($head) {
                $revision.commit = ([string] $head).Trim()
                $revision.dirty = (@(& git -C $repo status --porcelain 2>$null).Count -gt 0)
            }
        }
    }
    catch {
        # No git on PATH, or not a checkout: the block stays empty rather than the run failing.
    }
    return $revision
}

function Resolve-MeasurementCli {
    param(
        [string] $Repo,
        [string] $Configuration,
        [switch] $SkipBuild,
        [switch] $LeadingBlankLine,
        [switch] $DetailedErrors
    )

    if (-not $SkipBuild) {
        if ($LeadingBlankLine) { Write-Host '' }
        Write-Host 'Building...' -ForegroundColor Cyan
        dotnet build src/Parakeet.Cli -c $Configuration --nologo | Out-Null
        if ($LASTEXITCODE -ne 0) {
            if ($DetailedErrors) { throw "Build failed (exit $LASTEXITCODE)." }
            throw 'Build failed.'
        }
    }

    $exe = Join-Path $Repo "src/Parakeet.Cli/bin/$Configuration/net10.0/uindosill.exe"
    if (-not (Test-Path -LiteralPath $exe)) { $exe = Join-Path $Repo "src/Parakeet.Cli/bin/$Configuration/net10.0/uindosill" }
    if (-not (Test-Path -LiteralPath $exe)) {
        if ($DetailedErrors) { throw "CLI not found at $exe" }
        throw "Built executable not found. Run without -SkipBuild, or check bin/$Configuration/net10.0."
    }
    return $exe
}
