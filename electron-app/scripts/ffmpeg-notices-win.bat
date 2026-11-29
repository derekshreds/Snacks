@echo off
REM Checks the licence files that ship beside the Windows app's FFmpeg and writes SOURCE.txt next to them. Run from the
REM repository root by build-installer.bat and build-electron.bat. electron-app\ffmpeg\ is packed whole into
REM resources\ffmpeg\, so these travel with ffmpeg.exe and ffprobe.exe:
REM   LICENSE (or LICENSE.txt)  the GPL-3.0 text, from the top folder of gyan.dev's ffmpeg-8.1.x-full_build.zip
REM   README.txt                the same zip's description of the build: its configuration and the libraries it links
REM   SOURCE.txt                written here: the FFmpeg version and where its source and the build are
REM Exits 1, saying what to copy, when LICENSE or README.txt is missing.
setlocal
set "FFDIR=electron-app\ffmpeg"
set "FFLIC="
if exist "%FFDIR%\LICENSE" set "FFLIC=LICENSE"
if exist "%FFDIR%\LICENSE.txt" set "FFLIC=LICENSE.txt"
if not defined FFLIC goto missing
if not exist "%FFDIR%\README.txt" goto missing

set "FFVER="
for /f "tokens=3" %%v in ('%FFDIR%\ffmpeg.exe -hide_banner -version ^| findstr /b /c:"ffmpeg version"') do set "FFVER=%%v"
if not defined FFVER (
    echo ERROR: could not read the version of %FFDIR%\ffmpeg.exe.
    exit /b 1
)
for /f "tokens=1 delims=-" %%a in ("%FFVER%") do set "FFNUM=%%a"

> "%FFDIR%\SOURCE.txt" (
    echo FFmpeg in this folder: ffmpeg.exe and ffprobe.exe %FFVER%, gyan.dev's "full" build for Windows
    echo ^(https://www.gyan.dev/ffmpeg/builds/, release archive https://github.com/GyanD/codexffmpeg/releases/tag/%FFNUM%^).
    echo It is licensed under the GNU General Public License, version 3: the licence text is %FFLIC% beside this file.
    echo README.txt beside this file is the build's own description: its configuration and the libraries it links.
    echo Its source: FFmpeg's release source https://ffmpeg.org/releases/ffmpeg-%FFNUM%.tar.xz and the sources of the
    echo libraries README.txt lists ^(gyan.dev's build page links each one^).
)
echo FFmpeg licence files present ^(%FFLIC%, README.txt^); wrote %FFDIR%\SOURCE.txt.
exit /b 0

:missing
echo.
echo  ERROR: FFmpeg's licence files are missing from %FFDIR%\
echo  Copy them from the top folder of the same ffmpeg-8.1.x-full_build.zip as ffmpeg.exe and ffprobe.exe:
echo    LICENSE ^(the zip may name it LICENSE.txt^) and README.txt
echo  They ship with the app beside the binaries: FFmpeg's GPL licence and the build's description.
echo.
exit /b 1
