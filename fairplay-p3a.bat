@echo off
if not exist Z:\ (
    net use Z: "\\nonus\teachers"
    if errorlevel 1 (
        echo Failed to map Z: drive.
        pause
        exit /b 1
    )
)
cd /D Z:\hermant\public\p3-rec-windows
p3-rec.exe P3A
if errorlevel 1 pause
