@echo off
REM Snacks - the Windows release packages, collected flat into release-out\<version>\ with SHA256SUMS-windows.txt.
REM
REM   build-release.bat              Snacks (build-installer.bat) and Snacks Player (players\desktop: npm run package:win)
REM   build-release.bat --publish    afterwards, the same draft rule as scripts/release-draft.sh: a published v<version>
REM                                  stops it; no release creates the DRAFT "Snacks <version>" with
REM                                  release-notes\v<version>.md; a draft gets its notes refreshed; the files are uploaded
REM                                  with --clobber. Owner only (gh signed in); it never tags or publishes.
REM
REM Both installers are signed with the same certificate (signing\snacks-signing.pfx and signing\password.txt, set up by
REM create-cert.bat): CSC_LINK / CSC_KEY_PASSWORD, which electron-builder uses for both apps. The Mac builds the rest
REM (build-release.sh); the two folders share no file name, so all their files go onto the one release.

setlocal
cd /d "%~dp0"

set PUBLISH=0
if /i "%~1"=="--publish" set PUBLISH=1
if not "%~1"=="" if /i not "%~1"=="--publish" (
    echo Unknown option: %~1   ^(build-release.bat [--publish]^)
    exit /b 2
)

for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content 'Snacks\Snacks.csproj')).SelectSingleNode('//Version').InnerText"`) do set VERSION=%%v
for /f "usebackq delims=" %%v in (`node -p "require('./players/desktop/package.json').version"`) do set PLAYER_VERSION=%%v
if "%VERSION%"=="" ( echo ERROR: could not read the version from Snacks\Snacks.csproj & exit /b 1 )
if "%PLAYER_VERSION%"=="" ( echo ERROR: could not read the Player version & exit /b 1 )
set OUT=%~dp0release-out\%VERSION%

echo.
echo  =======================================================
echo   Snacks release %VERSION% for Windows  (Player %PLAYER_VERSION%)
echo  =======================================================
echo.

REM Preflight: tools and signing material (presence only).
where dotnet >nul 2>&1 || ( echo MISSING: the .NET 10 SDK & exit /b 1 )
where node   >nul 2>&1 || ( echo MISSING: Node.js 22+ & exit /b 1 )
if %PUBLISH%==1 ( where gh >nul 2>&1 || ( echo MISSING: the GitHub CLI ^(--publish^) & exit /b 1 ) )
set SIGNED=no
if exist "signing\snacks-signing.pfx" if exist "signing\password.txt" set SIGNED=yes
echo  Signing certificate: %SIGNED%
if not exist "%OUT%" mkdir "%OUT%"

REM 1. Snacks: build-installer.bat (it sets CSC_LINK / CSC_KEY_PASSWORD from signing\ for this session).
echo.
echo  ----- Snacks -----
set SNACKS_NO_PAUSE=1
call build-installer.bat
if not exist "electron-app\dist\Snacks-Setup-%VERSION%.exe" ( echo ERROR: the Snacks installer was not built & exit /b 1 )
for %%f in ("electron-app\dist\Snacks-Setup-%VERSION%.exe" "electron-app\dist\Snacks-Setup-%VERSION%.exe.blockmap" "electron-app\dist\latest.yml") do (
    if exist %%f move /y %%f "%OUT%\" >nul
)
if exist "electron-app\dist\win-unpacked" rmdir /s /q "electron-app\dist\win-unpacked"
if exist "electron-app\backend" rmdir /s /q "electron-app\backend"

REM 2. Snacks Player, signed with the same certificate (set again here so it does not depend on build-installer.bat).
echo.
echo  ----- Snacks Player -----
if "%SIGNED%"=="yes" set CSC_LINK=%~dp0signing\snacks-signing.pfx
if "%SIGNED%"=="yes" set /p CSC_KEY_PASSWORD=<signing\password.txt
pushd players\desktop
call npm ci
if errorlevel 1 ( popd & echo ERROR: npm ci failed in players\desktop & exit /b 1 )
call npm run package:win
if errorlevel 1 ( popd & echo ERROR: the Player package failed & exit /b 1 )
popd
if not exist "players\desktop\dist\Snacks-Player-%PLAYER_VERSION%-win-x64.exe" ( echo ERROR: the Player installer was not built & exit /b 1 )
for %%f in ("players\desktop\dist\Snacks-Player-%PLAYER_VERSION%-win-x64.exe" "players\desktop\dist\Snacks-Player-%PLAYER_VERSION%-win-x64.exe.blockmap" "players\desktop\dist\player.yml") do (
    if exist %%f move /y %%f "%OUT%\" >nul
)
if exist "players\desktop\dist\win-unpacked" rmdir /s /q "players\desktop\dist\win-unpacked"

REM Checksums, named for this machine so the Mac's SHA256SUMS-mac-linux.txt is never replaced. The folder reaches
REM PowerShell through an environment variable, not inside its quotes, so an apostrophe or other character in the path
REM cannot break the command.
set "SNACKS_SUMS_DIR=%OUT%"
powershell -NoProfile -Command "Set-Location -LiteralPath $env:SNACKS_SUMS_DIR; Get-ChildItem -File | Where-Object { $_.Name -ne 'SHA256SUMS-windows.txt' } | Sort-Object Name | ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name } | Set-Content -Encoding ascii 'SHA256SUMS-windows.txt'"
for %%s in ("%OUT%\SHA256SUMS-windows.txt") do if %%~zs equ 0 (
    echo ERROR: SHA256SUMS-windows.txt was not written in %OUT%.
    exit /b 1
)
if not exist "%OUT%\SHA256SUMS-windows.txt" (
    echo ERROR: SHA256SUMS-windows.txt was not written in %OUT%.
    exit /b 1
)

echo.
echo  =======================================================
echo   release-out\%VERSION%\
echo  =======================================================
dir /b "%OUT%"
echo.
if "%SIGNED%"=="no" echo  !!! NOT SIGNED: no signing\snacks-signing.pfx ^(create-cert.bat^): Windows installs no unsigned update by itself !!!
echo  Upload every file in %OUT% to the v%VERSION% release, names unchanged. Paste release-notes\v%VERSION%.md as the
echo  description ^(or use --publish^). Push Docker separately: ./build-release.sh --only docker --push.
echo  Then on GitHub: check the draft, push Docker, publish.

if %PUBLISH%==0 exit /b 0

REM --publish: the draft rule of scripts/release-draft.sh.
echo.
set TAG=v%VERSION%
set NOTES=release-notes\%TAG%.md
set STATE=none
for /f "usebackq delims=" %%s in (`gh release view %TAG% --json isDraft --jq .isDraft 2^>nul`) do set STATE=%%s
if "%STATE%"=="false" ( echo %TAG% is already published: nothing was changed. & exit /b 1 )
if "%STATE%"=="none" goto create_draft
if exist "%NOTES%" gh release edit %TAG% --notes-file "%NOTES%"
if exist "%NOTES%" echo Refreshed the notes of the draft %TAG%.
goto upload

:create_draft
if exist "%NOTES%" gh release create %TAG% --draft --title "Snacks %VERSION%" --notes-file "%NOTES%"
if not exist "%NOTES%" gh release create %TAG% --draft --title "Snacks %VERSION%" --notes ""
if errorlevel 1 ( echo ERROR: could not create the draft %TAG% & exit /b 1 )
echo Created the draft %TAG%.

:upload
for %%f in ("%OUT%\*") do (
    gh release upload %TAG% "%%~f" --clobber
    if errorlevel 1 ( echo ERROR: could not upload %%~nxf & exit /b 1 )
)
echo Uploaded release-out\%VERSION%\ to the draft %TAG% ^(it stays a draft until you publish it on GitHub^).
exit /b 0
