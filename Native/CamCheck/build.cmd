@echo off
rem Builds CamCheck.exe, a test tool that opens "PhoneBridge Camera" like a video app would.
setlocal
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
if not exist out mkdir out
cl /nologo /std:c++17 /O2 /EHsc /MT /W3 CamCheck.cpp /Fo"out\\" /Fe"out\CamCheck.exe" || exit /b 1
