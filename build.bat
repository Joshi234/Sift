@echo off
rem Builds Sift:
rem   dist\portable\Sift.exe          single-file portable exe
rem   dist\app\Sift\                  folder build (used by the installer)
rem   dist\Sift-Setup-<version>.exe   installer (needs NSIS: https://nsis.sourceforge.io)
rem Requires 64-bit Python 3.10+ on PATH.
setlocal
cd /d "%~dp0"
set VERSION=1.3.0

if not exist .venv (
    python -m venv .venv || goto :error
)
call .venv\Scripts\activate.bat || goto :error

python -m pip install --upgrade pip >nul
python -m pip install -r requirements.txt pyinstaller || goto :error
set QT_QPA_PLATFORM=offscreen
for %%T in (tests\test_*.py) do (
    echo.
    echo Running %%T
    python %%T || goto :error
)

set SIFT_MODE=onefile
python -m PyInstaller sift.spec --noconfirm --clean --distpath dist\portable || goto :error
set SIFT_MODE=onedir
python -m PyInstaller sift.spec --noconfirm --distpath dist\app || goto :error

set MAKENSIS=
where makensis >nul 2>nul && set MAKENSIS=makensis
if not defined MAKENSIS if exist "%ProgramFiles(x86)%\NSIS\makensis.exe" set MAKENSIS="%ProgramFiles(x86)%\NSIS\makensis.exe"
if not defined MAKENSIS if exist "%ProgramFiles%\NSIS\makensis.exe" set MAKENSIS="%ProgramFiles%\NSIS\makensis.exe"
if not defined MAKENSIS (
    echo.
    echo NSIS not found - skipping the installer. Install NSIS 3 and run this again.
    goto :done
)
%MAKENSIS% /V2 /DVERSION=%VERSION% installer\sift.nsi || goto :error

:done
echo.
echo Done. See the dist folder.
exit /b 0

:error
echo.
echo Build failed.
exit /b 1
