# Builds artifacts\msi\Shore-<version>-x64.msi: publishes the group server and the app self-contained for win-x64
# into one folder, then packs it with WiX v5 (docs/11-windows-deployment.md §2).
#   powershell -ExecutionPolicy Bypass -File deploy\build-msi.ps1
param(
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root 'artifacts\publish\win-x64'
$output = Join-Path $root 'artifacts\msi'

# Start clean: every file in the folder ends up in the MSI.
if (Test-Path $publish) {
    Remove-Item $publish -Recurse -Force
}

# The server first: the app's precompiled (ReadyToRun) copies of the libraries they share then win.
dotnet publish (Join-Path $root 'src\Shore.Server\Shore.Server.csproj') `
    -c $Configuration -r win-x64 --self-contained -o $publish -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the server failed ($LASTEXITCODE)" }

dotnet publish (Join-Path $root 'src\Shore.Desktop\Shore.Desktop.csproj') `
    -c $Configuration -r win-x64 --self-contained -o $publish -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# DebugType=None covers our own code only: SkiaSharp and HarfBuzz bring native debug symbols (~105 MB) nobody needs installed.
Get-ChildItem $publish -Filter *.pdb | Remove-Item

dotnet build (Join-Path $PSScriptRoot 'msi\Shore.Installer.wixproj') `
    -c $Configuration -o $output "-p:AppPublishDir=$publish\"
if ($LASTEXITCODE -ne 0) { throw "WiX build failed ($LASTEXITCODE)" }

Get-ChildItem $output -Filter *.msi | ForEach-Object { "{0}  {1:N1} MB" -f $_.FullName, ($_.Length / 1MB) }
