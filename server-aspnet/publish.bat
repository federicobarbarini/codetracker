@echo off
REM ============================================================
REM  Pubblicazione CodeTracker server (.NET 8) per IIS.
REM  Genera l'output di publish (con web.config per il modulo
REM  ANCM) nella sottocartella .\publish, pronta da copiare in
REM  C:\inetpub\wwwroot\CodeTracker.
REM
REM  Uso:
REM    publish.bat              -> pubblica in .\publish
REM    publish.bat "D:\percorso" -> pubblica nella cartella indicata
REM ============================================================
setlocal

set "PROJ=%~dp0CodeTracker.Server.csproj"
set "OUT=%~1"
if "%OUT%"=="" set "OUT=%~dp0publish"

echo.
echo Compilazione di CodeTracker...
echo.

dotnet build "%PROJ%" -c Release --nologo
if errorlevel 1 (
    echo.
    echo *** Compilazione FALLITA: pubblicazione annullata ***
    exit /b 1
)

echo.
echo Pubblicazione di CodeTracker in: "%OUT%"
echo.

REM Pulisce l'output precedente per evitare file residui.
if exist "%OUT%" rmdir /S /Q "%OUT%"

dotnet publish "%PROJ%" -c Release -o "%OUT%" --nologo
if errorlevel 1 (
    echo.
    echo *** Pubblicazione FALLITA ***
    exit /b 1
)

REM Copia lo script di creazione utenti accanto alla DLL pubblicata.
copy /Y "%~dp0add-user.bat" "%OUT%\" >nul

echo.
echo Pubblicazione completata in: "%OUT%"
echo Copia il contenuto in C:\inetpub\wwwroot\CodeTracker e modifica appsettings.json.
endlocal
