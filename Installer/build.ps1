# Builds Installer\out\PhoneBridge-Setup-<version>.exe
#   1. publishes PhoneBridge self-contained (no .NET needed on the target PC)
#   2. compiles PhoneBridge.iss with Inno Setup 6
# Build the webcam first (Native\PhoneBridgeCam\build.cmd); the publish picks up its DLL.
param([string]$Version = "1.0.0")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot

if (-not (Test-Path "$root\Native\PhoneBridgeCam\out\PhoneBridgeCam.dll")) {
	throw "Build the webcam first: Native\PhoneBridgeCam\build.cmd"
}
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
	Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 isn't installed: winget install JRSoftware.InnoSetup" }

Remove-Item -Recurse -Force "$PSScriptRoot\out" -ErrorAction SilentlyContinue
dotnet publish "$root\PhoneBridge.csproj" -c Release -r win-x64 --self-contained true -p:Version=$Version -o "$PSScriptRoot\out\app"
if ($LASTEXITCODE) { throw "dotnet publish failed" }

& $iscc /Q "/DAppVersion=$Version" "$PSScriptRoot\PhoneBridge.iss"
if ($LASTEXITCODE) { throw "Inno Setup failed" }
Get-Item "$PSScriptRoot\out\PhoneBridge-Setup-$Version.exe"
