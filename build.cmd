@echo off
rem Builds DeskBot.exe as one standalone file (no .NET needed on the target PC).
rem   dist\win-x64\DeskBot.exe    - for almost all Windows 10/11 PCs (also runs on ARM PCs)
rem   dist\win-arm64\DeskBot.exe  - native build for ARM PCs (Surface Pro X, Snapdragon laptops)
setlocal
cd /d "%~dp0"

set "DOTNET=dotnet"
if exist "%LOCALAPPDATA%\Microsoft\dotnet-sdk\dotnet.exe" set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet-sdk\dotnet.exe"

"%DOTNET%" --list-sdks | findstr /b "10." >nul
if errorlevel 1 (
  echo The .NET 10 SDK is needed to build DeskBot ^(only on this computer, not where DeskBot runs^).
  echo Install it with:  winget install Microsoft.DotNet.SDK.10
  exit /b 1
)

"%DOTNET%" publish DeskBot.csproj -c Release -r win-x64 -o dist\win-x64 || exit /b 1
"%DOTNET%" publish DeskBot.csproj -c Release -r win-arm64 -o dist\win-arm64 || exit /b 1

echo.
echo Done:
echo   dist\win-x64\DeskBot.exe
echo   dist\win-arm64\DeskBot.exe
