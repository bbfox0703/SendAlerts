@echo off
REM TC2-2: Quick test script for SendAlerts Alert Center
REM Usage: test-alert.bat [GroupName] [Message]
REM Example: test-alert.bat Critical "Test alert!"

setlocal

set "GROUP=%~1"
set "MESSAGE=%~2"

if "%GROUP%"=="" set "GROUP=Default"
if "%MESSAGE%"=="" set "MESSAGE=Test alert from batch script"

echo [test-alert] Sending alert to SendAlerts...
echo [test-alert] Group: "%GROUP%"
echo [test-alert] Message: "%MESSAGE%"

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0send-alert.ps1" -GroupName "%GROUP%" -Message "%MESSAGE%"

endlocal & exit /b %ERRORLEVEL%
