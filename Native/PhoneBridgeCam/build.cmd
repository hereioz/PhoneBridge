@echo off
rem Builds PhoneBridgeCam.dll (x64, Release) with the Visual Studio 2022 C++ Build Tools.
setlocal
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if not defined VS (echo Visual Studio C++ Build Tools not found & exit /b 1)
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
if not exist out mkdir out
cl /nologo /std:c++17 /O2 /EHsc /MT /W3 /DUNICODE /D_UNICODE /LD PhoneBridgeCam.cpp /Fo"out\\" /Fe"out\PhoneBridgeCam.dll" /link /DEF:PhoneBridgeCam.def runtimeobject.lib || exit /b 1
echo built %~dp0out\PhoneBridgeCam.dll
