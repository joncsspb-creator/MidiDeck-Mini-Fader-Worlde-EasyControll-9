@echo off
setlocal
set EXE=C:\DS\midideck\bin\Release\net9.0-windows\MidiDeck.exe
set RESULT=C:\DS\midideck\bin\Release\net9.0-windows\vmtest-result.txt
set LOG=%APPDATA%\MidiDeck\log.txt

if exist "%RESULT%" del "%RESULT%" >nul 2>&1

echo Running Voicemeeter Remote API test...
echo.
start /wait "" "%EXE%" --vmtest

echo ===== result =====
if exist "%RESULT%" (
    type "%RESULT%"
) else (
    echo [no result file] the app did not start or crashed
)

echo.
echo ===== log tail =====
if exist "%LOG%" (
    powershell -NoProfile -Command "Get-Content -Encoding UTF8 -Tail 12 '%LOG%'"
) else (
    echo [no log] %LOG%
)

echo.
pause
