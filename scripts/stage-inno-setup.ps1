<#
.SYNOPSIS
    Stage the pinned Inno Setup compiler in portable mode and print the ISCC.exe path.
.DESCRIPTION
    Downloads the official versioned installer, checks its SHA-256 against build/inno-setup.json,
    and extracts it to a fresh directory. Only the path goes to the success output stream.
    By default the directory is `packaging/inno-setup` in this checkout.
#>
[CmdletBinding()]
param(
    [string] $Destination = (Join-Path $PSScriptRoot '../packaging/inno-setup')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Inno Setup requires Windows.' }

$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../build/inno-setup.json') -Raw | ConvertFrom-Json
$directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $directory) { throw "Compiler destination already exists: $directory" }
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('uindosill-inno-' + [Guid]::NewGuid().ToString('N'))
[void] [IO.Directory]::CreateDirectory($scratch)
try {
    $installer = Join-Path $scratch "innosetup-$($pin.version).exe"
    Invoke-WebRequest -Uri $pin.url -OutFile $installer
    $hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
    if ($hash -ne $pin.sha256) { throw "Inno Setup $($pin.version) has an unexpected SHA-256: $hash" }

    Write-Host "Staging Inno Setup $($pin.version) in $directory"
    $start = [Diagnostics.ProcessStartInfo]::new($installer)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in '/PORTABLE=1', '/CURRENTUSER', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        '/SP-', "/DIR=$directory") {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (-not $process.WaitForExit(120000)) {
            $process.Kill($true)
            throw 'Portable Inno Setup did not finish within two minutes.'
        }
        if ($process.ExitCode -ne 0) { throw "Portable Inno Setup exited $($process.ExitCode)." }
    }
    finally { $process.Dispose() }

    $compiler = Join-Path $directory 'ISCC.exe'
    if (-not [IO.File]::Exists($compiler)) { throw "Portable Inno Setup did not create $compiler." }
    $compiler
}
finally {
    if ((Resolve-Path -LiteralPath $scratch).Path -eq $scratch) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
