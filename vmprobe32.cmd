@echo off
setlocal
cd /d C:\DS\midideck\tools\VmProbe32

echo Running 32-bit Voicemeeter probe (VoicemeeterRemote.dll)...
echo.

vmprobe32.exe

echo.
echo ===== result file =====
if exist vmprobe32-result.txt (
    type vmprobe32-result.txt
) else (
    echo [no result file]
)

echo.
pause
