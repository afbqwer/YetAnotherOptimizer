@echo off
setlocal
rem Builds the native stack-overflow logger shim (x64) and drops it into 1.7\Native.
rem The file must NOT live in 1.7\Assemblies: the game loads every dll there as a managed
rem mod assembly and a native dll would error on each startup.
rem Adjust MSVC/SDK roots if the toolchain moves; cl.exe from PATH and INCLUDE/LIB from an
rem existing VS developer prompt (or CI) take precedence.

set MSVC=D:\VS\VC\Tools\MSVC\14.51.36231
set SDK=D:\Windows Kits\10
set SDKVER=10.0.26100.0
set OUTDIR=..\..\1.7\Native

rem Prefer cl.exe already on PATH so the script also runs on a CI runner or in a developer
rem prompt, where the toolchain is not installed at the hardcoded root.
set CL_EXE=
for %%i in (cl.exe) do if not "%%~$PATH:i"=="" set CL_EXE=cl.exe
if not defined CL_EXE if exist "%MSVC%\bin\Hostx64\x64\cl.exe" set CL_EXE=%MSVC%\bin\Hostx64\x64\cl.exe
if not defined CL_EXE (
	echo cl.exe not found on PATH or at "%MSVC%\bin\Hostx64\x64\cl.exe" - update MSVC root in this script.
	exit /b 1
)

if "%INCLUDE%"=="" (
	set INCLUDE=%MSVC%\include;%SDK%\Include\%SDKVER%\um;%SDK%\Include\%SDKVER%\shared;%SDK%\Include\%SDKVER%\ucrt
	set LIB=%MSVC%\lib\x64;%SDK%\Lib\%SDKVER%\um\x64;%SDK%\Lib\%SDKVER%\ucrt\x64
)

if not exist "%OUTDIR%" mkdir "%OUTDIR%"

"%CL_EXE%" /nologo /LD /MT /O2 /W4 /GS- YaOptVeh.c /Fe:%OUTDIR%\YaOpt.NativeVEH.dll /Fo:YaOptVeh.obj /link /IMPLIB:YaOptVeh.lib
if errorlevel 1 exit /b 1
del YaOptVeh.lib YaOptVeh.exp >nul 2>nul
echo YaOpt.NativeVEH.dll build OK
rem Explicit success: a stray errorlevel from the caller's shell must not fail the build.
exit /b 0
