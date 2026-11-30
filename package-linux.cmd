@echo off
rem Builds the Linux download into .\dist-linux. Needs the .NET 8 SDK and Git for Windows (for sh); Windows 10+ already has tar.
rem   package-linux.cmd 0.3.0
rem Everything it prints is also saved in package-linux.log, and the window waits for a key when you started it by double-clicking.
setlocal
cd /d "%~dp0"
set VERSION=%~1
if "%VERSION%"=="" set VERSION=0.0.0-dev

rem Was this started by double-clicking (a new window that closes by itself) rather than from a terminal?
set DOUBLECLICK=0
echo %cmdcmdline% | find /i "%~nx0" >nul && echo %cmdcmdline% | find /i "/c" >nul && set DOUBLECLICK=1

set SHELLEXE=
where sh >nul 2>nul && set SHELLEXE=sh
if not defined SHELLEXE if exist "%ProgramFiles%\Git\bin\sh.exe" set "SHELLEXE=%ProgramFiles%\Git\bin\sh.exe"
if not defined SHELLEXE if exist "%ProgramFiles(x86)%\Git\bin\sh.exe" set "SHELLEXE=%ProgramFiles(x86)%\Git\bin\sh.exe"
if not defined SHELLEXE (
  echo This needs "sh". Install Git for Windows ^(https://git-scm.com/download/win^), or run package-linux.sh from WSL.
  set RC=1
  goto :done
)

where dotnet >nul 2>nul
if errorlevel 1 (
  echo The .NET 8 SDK was not found. Install it from https://dotnet.microsoft.com/download and try again.
  set RC=1
  goto :done
)

echo Building version %VERSION% ... ^(log: %~dp0package-linux.log^)
"%SHELLEXE%" "%~dp0package-linux.sh" %VERSION% > "%~dp0package-linux.log" 2>&1
set RC=%ERRORLEVEL%
type "%~dp0package-linux.log"

:done
echo.
if "%RC%"=="0" (echo Finished OK.) else (echo FAILED with code %RC%. The messages above say why; they are also in package-linux.log.)
if "%DOUBLECLICK%"=="1" pause
exit /b %RC%
