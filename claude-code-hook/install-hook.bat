@echo off
REM ============================================================
REM  CodeTracker — installa il tracking del tempo di Claude Code
REM  (terminale) su questo PC: copia lo script in %APPDATA%,
REM  salva la configurazione e registra gli hook in
REM  %USERPROFILE%\.claude\settings.json.
REM
REM  Uso:
REM    install-hook.bat
REM        chiede URL del server e API key
REM    install-hook.bat "http://server/CodeTracker" "ct_xxxx"
REM        installazione non interattiva (utile per deploy)
REM ============================================================
setlocal

where node >nul 2>nul
if errorlevel 1 (
    echo.
    echo *** Node.js non trovato nel PATH. Installalo da https://nodejs.org ***
    echo     ^(serve sia per l'installer sia per l'invio degli heartbeat^)
    exit /b 1
)

set "URL=%~1"
set "KEY=%~2"

if "%URL%"=="" set /p "URL=URL del server CodeTracker (es. http://server/CodeTracker): "
if "%KEY%"=="" set /p "KEY=API key personale (ct_...): "

echo.
node "%~dp0install.js" "%URL%" "%KEY%"
set "RC=%ERRORLEVEL%"

echo.
if "%RC%"=="0" (
    echo Installazione completata.
) else (
    echo *** Installazione FALLITA ^(codice %RC%^) ***
)
endlocal & exit /b %RC%
