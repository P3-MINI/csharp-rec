@echo off
setlocal
set "SHARE=\\nonus.mini.pw.edu.pl\teachers"
set "APP_EXE=%SHARE%\hermant\public\p3-rec-windows\p3-rec.exe"

if not exist "%APP_EXE%" (
    "%SystemRoot%\System32\net.exe" use "%SHARE%" /persistent:no
    if errorlevel 1 (
        echo Failed to connect to %SHARE%. Please inform your TA.
        pause
        exit /b 1
    )
)

if not exist "%APP_EXE%" (
    echo FairPlay Recorder executable not found at %APP_EXE%. Please inform your TA.
    pause
    exit /b 1
)

start "" /D "%SystemRoot%" "%APP_EXE%"
if errorlevel 1 (
    echo Failed to launch FairPlay Recorder. Please inform your TA.
    pause
    exit /b 1
)
