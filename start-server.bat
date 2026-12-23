@echo off
rem Starts the GlassLink DMC (.NET, tray icon) from a checkout. It is built first every time (incremental: quick when
rem nothing changed, and never a stale build after git pull), and the first run copies config.example.json to
rem config.json. Needs the .NET 11 SDK. Only one DMC can run at a time.
cd /d "%~dp0"
if not exist "config.json" copy "config.example.json" "config.json" >nul
dotnet build dotnet\GlassLink.slnx -c Release -nologo -v q
if errorlevel 1 (
  echo.
  echo The build failed, so GlassLink was not started.
  pause
  exit /b 1
)
start "" "dotnet\src\GlassLink.Dmc\bin\Release\net11.0-windows10.0.26100.0\GlassLink.exe" --config "%~dp0config.json"
