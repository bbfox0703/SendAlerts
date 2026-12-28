@echo off
setlocal
cd /d "%~dp0" || exit /b 1
set OUTDIR=.\publish
if exist "%OUTDIR%" rd /s /q "%OUTDIR%"
if exist "%OUTDIR%" (echo Cannot clean %OUTDIR% - is SendAlerts running? & exit /b 1)
md "%OUTDIR%"
dotnet publish "SendAlerts.Desktop\SendAlerts.Desktop.csproj" -c Release -r win-x64 -o "%OUTDIR%" || exit /b 1
dotnet publish "SendAlerts.Cli\SendAlerts.Cli.csproj" -c Release -r win-x64 -o "%OUTDIR%" || exit /b 1
dotnet publish "SendAlerts.Watchdog\SendAlerts.Watchdog.csproj" -c Release -r win-x64 -o "%OUTDIR%" || exit /b 1
