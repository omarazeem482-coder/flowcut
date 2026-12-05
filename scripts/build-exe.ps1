<#
.SYNOPSIS
  Builds FlowCut.exe — no Visual Studio needed.

.DESCRIPTION
  1. Installs the .NET 8 SDK if it's missing (winget, or a private copy in .dotnet\).
  2. Downloads FFmpeg into src\FlowCut.App\ffmpeg if it's missing.
  3. Publishes a self-contained app to dist\FlowCut-<arch>\FlowCut.exe and zips it.
  4. Optionally adds a Desktop shortcut.

  Run:  powershell -ExecutionPolicy Bypass -File scripts\build-exe.ps1
  Or double-click Build-FlowCut.cmd in the repository folder.
#>
param(
    [ValidateSet("x64", "ARM64")] [string]$Arch = $(if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "ARM64" } else { "x64" }),
    [switch]$NoShortcut
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
Set-Location $root

function Step($msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }

# ---- 1. .NET 8 SDK -----------------------------------------------------------
Step "Checking for the .NET 8 SDK"
$dotnet = "dotnet"
$hasSdk = $false
try { $hasSdk = (& dotnet --list-sdks 2>$null) -match "^8\." } catch { }
if (-not $hasSdk) {
    $local = Join-Path $root ".dotnet\dotnet.exe"
    if (Test-Path $local) { $dotnet = $local; $hasSdk = $true }
}
if (-not $hasSdk) {
    Write-Host "Installing the .NET 8 SDK (one time)..."
    $installed = $false
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        winget install --id Microsoft.DotNet.SDK.8 --silent --accept-package-agreements --accept-source-agreements
        $env:PATH = [Environment]::GetEnvironmentVariable("PATH", "Machine") + ";" + [Environment]::GetEnvironmentVariable("PATH", "User")
        try { $installed = (& dotnet --list-sdks 2>$null) -match "^8\." } catch { }
    }
    if (-not $installed) {
        $script = Join-Path $env:TEMP "dotnet-install.ps1"
        Invoke-WebRequest "https://dot.net/v1/dotnet-install.ps1" -OutFile $script -UseBasicParsing
        & $script -Channel 8.0 -InstallDir (Join-Path $root ".dotnet")
        $dotnet = Join-Path $root ".dotnet\dotnet.exe"
    }
}
& $dotnet --version

# ---- 2. FFmpeg ------------------------------------------------------------------
$ff = Join-Path $root "src\FlowCut.App\ffmpeg"
if (-not ((Test-Path "$ff\ffmpeg.exe") -and (Test-Path "$ff\ffprobe.exe"))) {
    Step "Downloading FFmpeg (one time)"
    & (Join-Path $PSScriptRoot "get-ffmpeg.ps1")
}

# ---- 3. Publish -------------------------------------------------------------------
$rid = "win-" + $Arch.ToLower()
$out = Join-Path $root "dist\FlowCut-$Arch"
Step "Building FlowCut ($Arch) — the first build downloads packages and takes a few minutes"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
& $dotnet publish "src\FlowCut.App\FlowCut.App.csproj" -c Release -p:Platform=$Arch -r $rid --self-contained true -o $out
if ($LASTEXITCODE -ne 0) { throw "Build failed (see the errors above)." }

$exe = Join-Path $out "FlowCut.exe"
if (-not (Test-Path $exe)) { throw "Build finished but FlowCut.exe is missing." }

$zip = Join-Path $root "dist\FlowCut-$Arch.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path "$out\*" -DestinationPath $zip

# ---- 4. Shortcut --------------------------------------------------------------------
if (-not $NoShortcut) {
    $lnk = Join-Path ([Environment]::GetFolderPath("Desktop")) "FlowCut.lnk"
    $sh = New-Object -ComObject WScript.Shell
    $s = $sh.CreateShortcut($lnk)
    $s.TargetPath = $exe
    $s.WorkingDirectory = $out
    $s.IconLocation = "$exe,0"
    $s.Save()
}

Write-Host "`nDone!" -ForegroundColor Green
Write-Host "  App:      $exe"
Write-Host "  Zip:      $zip   (copy this to any Windows 10/11 PC; nothing else to install)"
if (-not $NoShortcut) { Write-Host "  Shortcut: on your Desktop" }
Start-Process $exe
