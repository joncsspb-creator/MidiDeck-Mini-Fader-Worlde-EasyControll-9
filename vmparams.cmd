@echo off
setlocal
set EXE=C:\DS\midideck\bin\Release\net9.0-windows\MidiDeck.exe
set RESULT=C:\DS\midideck\bin\Release\net9.0-windows\vmparams-result.txt

if exist "%RESULT%" del "%RESULT%" >nul 2>&1

echo Probing Voicemeeter parameters...
echo.
start /wait "" "%EXE%" --vmparams

echo ===== supported parameters =====
if exist "%RESULT%" (
    type "%RESULT%"
) else (
    echo [no result file]
)

echo.
pause
