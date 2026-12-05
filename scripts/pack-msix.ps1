# Builds a Microsoft Store package (.msix) from a published FlowCut folder.
# The Store signs the package itself, so this one is left unsigned.
param(
  [Parameter(Mandatory)] [string] $Source,   # e.g. dist/FlowCut-x64
  [Parameter(Mandatory)] [string] $Arch,     # x64 or ARM64
  [Parameter(Mandatory)] [string] $Version,  # Major.Minor.Build.0 (the Store needs the last part to be 0)
  [string] $Output = "dist/FlowCut-$Arch.msix"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$cfg = Get-Content "$root/installer/msix/store.json" -Raw | ConvertFrom-Json

$stage = Join-Path ([IO.Path]::GetTempPath()) "flowcut-msix-$Arch"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
Copy-Item $Source $stage -Recurse
Copy-Item "$root/installer/msix/StoreAssets" "$stage/StoreAssets" -Recurse

$esc = { param($s) [Security.SecurityElement]::Escape($s) }
$manifest = (Get-Content "$root/installer/msix/AppxManifest.xml" -Raw).
  Replace('$NAME$', (& $esc $cfg.Name)).
  Replace('$PUBLISHER$', (& $esc $cfg.Publisher)).
  Replace('$PUBLISHERNAME$', (& $esc $cfg.PublisherDisplayName)).
  Replace('$DISPLAYNAME$', (& $esc $cfg.DisplayName)).
  Replace('$VERSION$', $Version).
  Replace('$ARCH$', $Arch.ToLower())
Set-Content "$stage/AppxManifest.xml" $manifest -Encoding UTF8

$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" |
  Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (-not $makeappx) { throw "makeappx.exe not found (install the Windows SDK)." }

New-Item (Split-Path $Output) -ItemType Directory -Force | Out-Null
& $makeappx.FullName pack /d $stage /p $Output /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed" }
Get-Item $Output | Format-List Name, Length
