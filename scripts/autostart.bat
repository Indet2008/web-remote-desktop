@echo off
setlocal

net session >nul 2>&1
if errorlevel 1 (
    if "%~1"=="" (
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    ) else (
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%~1' -Verb RunAs"
    )
    exit /b
)

set "EXE=%~dp0Remote.exe"
if not exist "%EXE%" (
    echo [Remote] Remote.exe not found.
    echo Put autostart.bat in the same folder as Remote.exe and run it again.
    pause
    exit /b 1
)

if /i "%~1"=="off" (
    "%EXE%" --autostart off
) else (
    "%EXE%" --autostart on
)
