@echo off
setlocal
set "targets=win-x86 win-x64 win-arm64 osx-x64 osx-arm64 linux-x64 linux-arm64"
if not "%~2"=="" goto :usage
if "%~1"=="" goto :publish

for %%R in (%targets%) do if "%~1"=="%%R" (
    set "targets=%%R"
    goto :publish
)
goto :usage

:publish
for %%R in (%targets%) do (
    echo Publishing SimpleShare for %%R
    dotnet publish "%~dp0SimpleShare\SimpleShare.csproj" -c Release -r %%R --self-contained true -p:PublishTrimmed=true -o "%~dp0artifacts\publish\%%R"
    if errorlevel 1 exit /b 1
)
exit /b 0

:usage
echo Usage: publish.bat [win-x86^|win-x64^|win-arm64^|osx-x64^|osx-arm64^|linux-x64^|linux-arm64] 1>&2
exit /b 2
