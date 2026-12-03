@echo off
net use Z: "\\nonus\teachers"
cd /D Z:\hermant\public\p3-rec-windows
p3-rec.exe P3Z
