@echo off
rem Windows の VM の中で Tsuzuri と AiLink をビルドする（tools/win-build.sh が Mac から呼ぶ。Windows でそのまま動かしてもよい）
chcp 65001 >nul
setlocal
set "ROOT=%~dp0.."
for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -products * -find MSBuild\**\Bin\MSBuild.exe`) do set "MSBUILD=%%i"
if not defined MSBUILD (
  echo MSBuild が見つかりません（Visual Studio を入れてください）
  exit /b 2
)
set "TARGET=%~1"
set "APP=%~n1"
if "%TARGET%"=="" set "TARGET=Tsuzuri.sln"
if "%APP%"=="" set "APP=Tsuzuri"
tasklist /fi "imagename eq %APP%.exe" /nh | find /i "%APP%.exe" >nul && (
  echo %APP% が動いています。閉じてからビルドしてください（出力の exe を上書きできないため）
  exit /b 3
)
"%MSBUILD%" "%ROOT%\%TARGET%" /restore /m /p:Configuration=Release /v:minimal /nologo /clp:Summary;ErrorsOnly;WarningsOnly
exit /b %ERRORLEVEL%
