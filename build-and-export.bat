@echo off
REM Snacks - multi-arch Docker image (linux/amd64 + linux/arm64)
REM
REM   build-and-export.bat          Step 1: build both architectures (nothing is pushed).
REM   build-and-export.bat push     Step 2 (PUSHES): publish both architectures to Docker Hub as
REM                                 derekshreds/snacks-docker and derekshreds/snacksweb, tags
REM                                 :latest and :VERSION. Asks for confirmation first.
REM
REM Builds run in the buildx builder "snacks-builder" (set SNACKS_BUILDX_BUILDER to use another),
REM a docker-container builder as multi-platform builds need, created on first use. Step 2 reuses
REM Step 1's cache, so it only uploads. Mirrors build-and-export.sh.

set VERSION=3.5.0
set PLATFORMS=linux/amd64,linux/arm64
if "%SNACKS_BUILDX_BUILDER%"=="" (set BUILDER=snacks-builder) else (set BUILDER=%SNACKS_BUILDX_BUILDER%)
set TAGS=--tag derekshreds/snacks-docker:latest --tag derekshreds/snacks-docker:%VERSION% --tag derekshreds/snacksweb:latest --tag derekshreds/snacksweb:%VERSION%

echo Snacks Docker image v%VERSION%
echo ===============================
echo.

docker buildx inspect %BUILDER% >nul 2>&1
if %errorlevel% neq 0 (
    echo Creating buildx builder "%BUILDER%" ^(docker-container driver^)...
    docker buildx create --name %BUILDER% --driver docker-container >nul
    if errorlevel 1 (
        echo ERROR: could not create the buildx builder.
        pause
        exit /b 1
    )
)

if /i "%~1"=="push" goto push

REM ---------------------------------------------------------------------------
REM Step 1: build both architectures (cache only, nothing leaves this machine)
REM ---------------------------------------------------------------------------
echo [Step 1] Building %PLATFORMS% (nothing is pushed)...
docker buildx build --builder %BUILDER% --platform %PLATFORMS% %TAGS% --provenance=false --sbom=false --output type=cacheonly -f Snacks/Dockerfile .
if %errorlevel% neq 0 (
    echo ERROR: Docker build failed.
    pause
    exit /b 1
)
echo.
echo Build complete for %PLATFORMS%.
echo.
echo   Step 2 (publishes to Docker Hub - run it yourself when ready):
echo     build-and-export.bat push
echo.
pause
exit /b 0

REM ---------------------------------------------------------------------------
REM Step 2: PUSH both architectures to Docker Hub
REM ---------------------------------------------------------------------------
:push
echo Step 2 PUSHES %PLATFORMS% to Docker Hub with these tags:
echo   derekshreds/snacks-docker:latest
echo   derekshreds/snacks-docker:%VERSION%
echo   derekshreds/snacksweb:latest
echo   derekshreds/snacksweb:%VERSION%
echo.
set /p CONFIRM="Type PUSH to continue, anything else to abort: "
if not "%CONFIRM%"=="PUSH" (
    echo Aborted.
    pause
    exit /b 1
)
echo.
docker buildx build --builder %BUILDER% --platform %PLATFORMS% %TAGS% --provenance=false --sbom=false --push -f Snacks/Dockerfile .
if %errorlevel% neq 0 (
    echo ERROR: Docker push failed. Make sure you are logged in:
    echo   docker login
    pause
    exit /b 1
)
echo Push complete. Verify with:
echo   docker buildx imagetools inspect derekshreds/snacks-docker:%VERSION%
echo.

echo Done! Now on your NAS:
echo.
echo   1. In Container Station:
echo      - Applications ^> Create
echo      - Paste contents of deploy-compose.yml
echo      - Update the video library path to your NAS media folder
echo      - Click Create
echo.
echo   2. Access Snacks at http://YOUR-NAS-IP:6767
echo.

pause
