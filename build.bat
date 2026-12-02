@echo off
rem Builds Sift 2 (Rust engine + Avalonia app). Needs: Rust (cargo), .NET SDK 8+, optionally NSIS 3.
rem
rem   build.bat                run all tests, then build everything
rem   build.bat --test-only    run the Rust and .NET tests and stop
rem   build.bat --no-test      skip the tests
rem   build.bat --no-installer skip the NSIS step
rem
rem Output:
rem   dist\app\win-x64\               folder build (Sift.exe + sift-engine.exe), packaged by the installer
rem   dist\portable\                  single-file Sift.exe + sift-engine.exe
rem   dist\Sift-Portable.zip          the portable folder zipped
rem   dist\Sift-Setup-<version>.exe   installer (needs NSIS: https://nsis.sourceforge.io)
setlocal enabledelayedexpansion
cd /d "%~dp0"

set TEST_ONLY=0
set NO_TEST=0
set NO_INSTALLER=0
:args
if "%~1"=="" goto :argsdone
if /I "%~1"=="--test-only" (set TEST_ONLY=1) else if /I "%~1"=="--no-test" (set NO_TEST=1) else if /I "%~1"=="--no-installer" (set NO_INSTALLER=1) else (
    echo Unknown option: %~1
    exit /b 2
)
shift
goto :args
:argsdone

set /p VERSION=<VERSION
set RID=win-x64
set DOTNET_NOLOGO=1
set DOTNET_CLI_TELEMETRY_OPTOUT=1

if %NO_TEST%==0 (
    echo === cargo test ===
    pushd rust
    cargo test --workspace --release || (popd & goto :error)
    popd
    echo === dotnet test ===
    dotnet test app\Sift.sln -c Release || goto :error
    echo.
    echo All tests passed.
)
if %TEST_ONLY%==1 exit /b 0

echo === cargo build ===
pushd rust
cargo build --release || (popd & goto :error)
popd
set ENGINE=rust\target\release\sift-engine.exe
if not exist "%ENGINE%" (
    echo %ENGINE% was not produced.
    goto :error
)

if exist dist rmdir /s /q dist

echo === publish folder build ===
dotnet publish app\src\Sift.App -c Release -r %RID% --self-contained -p:Version=%VERSION% -o dist\app\%RID% || goto :error
copy /y "%ENGINE%" dist\app\%RID%\ >nul || goto :error

echo === publish portable single-file build ===
dotnet publish app\src\Sift.App -c Release -r %RID% --self-contained -p:Version=%VERSION% ^
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist\portable || goto :error
copy /y "%ENGINE%" dist\portable\ >nul || goto :error
del /q dist\portable\*.pdb 2>nul
powershell -NoProfile -Command "Compress-Archive -Path 'dist\portable\*' -DestinationPath 'dist\Sift-Portable.zip' -Force" || goto :error

if %NO_INSTALLER%==1 goto :done
set MAKENSIS=
where makensis >nul 2>nul && set MAKENSIS=makensis
if not defined MAKENSIS if exist "%ProgramFiles(x86)%\NSIS\makensis.exe" set MAKENSIS="%ProgramFiles(x86)%\NSIS\makensis.exe"
if not defined MAKENSIS if exist "%ProgramFiles%\NSIS\makensis.exe" set MAKENSIS="%ProgramFiles%\NSIS\makensis.exe"
if not defined MAKENSIS (
    echo.
    echo NSIS not found - skipping the installer. Install NSIS 3 and run this again.
    goto :done
)
echo === installer ===
powershell -NoProfile -ExecutionPolicy Bypass -File tools\make_nsis_filelist.ps1 -SourceDir dist\app\%RID% -Out dist\installer-files.nsh || goto :error
%MAKENSIS% /V2 /DVERSION=%VERSION% installer\sift.nsi || goto :error

:done
echo.
echo Done. See the dist folder.
exit /b 0

:error
echo.
echo Build failed.
exit /b 1
