@echo off
setlocal EnableExtensions DisableDelayedExpansion
if /i "%~1"=="-h" goto help
if /i "%~1"=="--help" goto help
if not "%~1"=="" exit /b 1
set "rc=1"
set "csc="
for %%D in (Framework64 Framework) do if not defined csc if exist "%SystemRoot%\Microsoft.NET\%%D\v4.0.30319\csc.exe" set "csc=%SystemRoot%\Microsoft.NET\%%D\v4.0.30319\csc.exe"
if not defined csc (
    echo .NET Framework 4.x C# compiler not found. 1>&2
    goto finish
)
set "refs="
for %%A in (Microsoft.VisualBasic System.Net.Http System.Web.Extensions) do (
    set "assembly=%%A"
    call :reference
    if errorlevel 1 goto finish
)
pushd "%~dp0" || goto finish
set "root=%CD%"
set "dest=%~dp0output"
set /a total=0,failed=0 >nul
call :walk
popd
if %total% equ 0 echo No .cs files found.
echo Compiled %total% source files; failures: %failed%.
if %total% gtr 0 if %failed% equ 0 set "rc=0"
:finish
pause
exit /b %rc%

:reference
for %%D in ("%csc%") do set "dll=%%~dpD%assembly%.dll"
if not exist "%dll%" for /d %%D in ("%SystemRoot%\Microsoft.NET\assembly\GAC_MSIL\%assembly%\v4.0_*") do if exist "%%~fD\%assembly%.dll" set "dll=%%~fD\%assembly%.dll"
if not exist "%dll%" (
    echo Missing framework assembly: %assembly% 1>&2
    exit /b 1
)
set refs=%refs% /reference:"%dll%"
exit /b 0

:walk
for %%F in (*.cs) do if /i "%%~xF"==".cs" (
    if not exist "%dest%\." mkdir "%dest%"
    set /a total+=1 >nul
    echo Building "%%~fF"
    "%csc%" /nologo /target:winexe /optimize+ /codepage:65001 %refs% /out:"%dest%\%%~nF.exe" "%%~fF"
    if errorlevel 1 set /a failed+=1 >nul
)
for /f "eol=| delims=" %%D in ('dir /b /ad-l 2^>nul') do if /i not "%%D"==".git" (
    set "child=%%D"
    call :descend
)
exit /b

:descend
if /i "%CD%"=="%root%" if /i "%child%"=="output" exit /b
pushd "%child%" || (set /a failed+=1 >nul & exit /b)
set "dest=%dest%\%child%"
call :walk
for %%P in ("%dest%\..") do set "dest=%%~fP"
popd
exit /b

:help
echo Usage: build_csharp_tools.bat [-h ^| --help]
echo Compile standalone .cs files into matching folders under output.
echo Existing executables are replaced. The window pauses after the build.
echo   -h, --help   Show this help and exit.
exit /b 0
