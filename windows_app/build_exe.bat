@echo off
title Build AirWave Wireless Speaker (.exe)
cd /d "%~dp0"

echo Installing PyInstaller (if needed)...
python -m pip install --upgrade pyinstaller || goto :err

echo Building standalone Windows executable...
python -m PyInstaller --noconfirm --onefile --windowed --name "AirWaveWirelessSpeaker" "lossless_speaker_app.py" || goto :err

echo.
echo Done! Your standalone Windows app is ready at:
echo   %~dp0dist\AirWaveWirelessSpeaker.exe
echo.
pause
exit /b 0

:err
echo Build failed. Make sure Python 3 is installed on Windows.
pause
exit /b 1
