@echo off
setlocal EnableDelayedExpansion

set "LATEST_VERSION=0.113.0"
set "BUILD_TARGET=latest"
set "BUILD_TARGET_SET=0"
set "NO_DEPLOY=0"
set "BUILD_PROPERTIES="
pushd "%~dp0"

:parse_args
if "%~1"=="" goto args_parsed
if /I "%~1"=="--no-deploy" (
    set "NO_DEPLOY=1"
    shift
    goto parse_args
)
if "%BUILD_TARGET_SET%"=="1" goto unknown_argument
set "BUILD_TARGET=%~1"
set "BUILD_TARGET_SET=1"
shift
goto parse_args

:args_parsed
if "%NO_DEPLOY%"=="1" (
    for /f %%I in ('powershell -NoProfile -Command "[guid]::NewGuid().ToString('N')"') do set "BUILD_ID=%%I"
    set "STAGING_BASE=%TEMP%\STS2-FBECore-no-deploy\!BUILD_ID!"
    set "STAGING_ROOT=!STAGING_BASE!\FBECore"
    set BUILD_PROPERTIES=-p:IsolatedBuild=true "-p:DispatchPublishDir=!STAGING_ROOT!" "-p:LocalDependenciesRoot=!STAGING_BASE!\Dependencies"
    echo Game mod deployment disabled.
    echo Package staging directory: !STAGING_ROOT!
    echo.
)

if /I "%BUILD_TARGET%"=="all" goto build_all
if /I "%BUILD_TARGET%"=="latest" goto build_latest
if /I "%BUILD_TARGET%"=="help" goto help
if /I "%BUILD_TARGET%"=="-h" goto help
if /I "%BUILD_TARGET%"=="/?" goto help
goto build_specific

:build_latest
echo Building latest STS2 version: %LATEST_VERSION%
dotnet build -t:CurrentVersion -c "Release %LATEST_VERSION%" %BUILD_PROPERTIES%
set "RESULT=%ERRORLEVEL%"
goto end

:build_all
echo Building all supported STS2 versions...
dotnet build -t:AllVersion -c "Release %LATEST_VERSION%" %BUILD_PROPERTIES%
set "RESULT=%ERRORLEVEL%"
goto end

:build_specific
set "TARGET_VERSION=%BUILD_TARGET%"
echo Building STS2 version: %TARGET_VERSION%
dotnet build -t:CurrentVersion -c "Release %TARGET_VERSION%" %BUILD_PROPERTIES%
set "RESULT=%ERRORLEVEL%"
goto end

:unknown_argument
echo Unknown extra argument: %~1
echo Run build help for usage.
set "RESULT=2"
goto end

:help
echo Usage:
echo.
echo   build [latest^|all^|0.107.1^|0.113.0] [--no-deploy]
echo.
echo --no-deploy may appear before or after the version target. It writes the complete package
echo and dependency mirror to a unique system temporary directory without publishing to the game.
set "RESULT=0"
goto end

:end
popd
exit /b %RESULT%
