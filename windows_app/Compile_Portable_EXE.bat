@echo off
title Compile AirWave Wireless Speaker (Portable EXE)
pushd "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo Could not find built-in Windows C# compiler (csc.exe).
    pause
    popd
    exit /b 1
)

echo Compiling standalone portable AirWaveWirelessSpeaker.exe...
"%CSC%" /nologo /optimize+ /target:winexe /out:"AirWaveWirelessSpeaker.exe" ^
  /r:System.dll ^
  /r:System.Core.dll ^
  /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll ^
  /r:System.IO.Compression.FileSystem.dll ^
  /r:System.Web.Extensions.dll ^
  "AirWaveWirelessSpeaker.cs"

if errorlevel 1 (
    echo.
    echo Compilation failed!
    pause
    popd
    exit /b 1
)

echo.
echo SUCCESS! Portable executable created:
echo   %~dp0AirWaveWirelessSpeaker.exe
echo.
echo You can copy AirWaveWirelessSpeaker.exe anywhere on Windows (no Python needed!).
echo Launching it now...
popd
start "" "%~dp0AirWaveWirelessSpeaker.exe"
exit /b 0
