@echo off
REM ============================================================
REM  Crea un utente CodeTracker e ne stampa la API key.
REM  Usa la connection string in appsettings.json (stesso DB del sito).
REM
REM  Uso:
REM    add-user.bat                       -> chiede il nome in modo interattivo
REM    add-user.bat "Mario Rossi"         -> crea l'utente
REM    add-user.bat "Mario Rossi" --admin -> crea un utente amministratore
REM
REM  Cerca la DLL pubblicata accanto a questo script, poi in .\publish;
REM  se non la trova, esegue dal progetto con "dotnet run".
REM  Si sposta nella cartella della DLL cosi' che appsettings.json venga
REM  letto dalla posizione corretta.
REM ============================================================
setlocal

set "NAME=%~1"
set "ADMIN=%~2"

if "%NAME%"=="" set /p "NAME=Nome utente: "
if "%NAME%"=="" (
    echo Nessun nome indicato.
    echo.
    pause
    exit /b 1
)

echo.
if exist "%~dp0CodeTracker.Server.dll" (
    pushd "%~dp0"
    dotnet CodeTracker.Server.dll add-user "%NAME%" %ADMIN%
    set "RC=%errorlevel%"
    popd
) else if exist "%~dp0publish\CodeTracker.Server.dll" (
    pushd "%~dp0publish"
    dotnet CodeTracker.Server.dll add-user "%NAME%" %ADMIN%
    set "RC=%errorlevel%"
    popd
) else (
    dotnet run --project "%~dp0CodeTracker.Server.csproj" -c Release -- add-user "%NAME%" %ADMIN%
    set "RC=%errorlevel%"
)

if not "%RC%"=="0" (
    echo.
    echo *** Creazione utente FALLITA ^(codice %RC%^) ***
    echo.
    pause
    exit /b %RC%
)

echo.
echo Annota l'API key qui sopra: viene mostrata solo ora.
echo.
pause
endlocal
