@echo off
title AirWave Wireless Speaker
cd /d "%~dp0"

where pythonw >nul 2>&1
if %errorlevel%==0 (
    start "" pythonw "lossless_speaker_app.py"
    exit /b 0
)

where python >nul 2>&1
if %errorlevel%==0 (
    python "lossless_speaker_app.py"
    exit /b 0
)

echo.
echo Python 3 was not found on Windows.
echo Install it with:
echo     winget install Python.Python.3.12
echo.
pause
