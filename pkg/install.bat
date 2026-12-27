@echo off
chcp 65001 >nul
net session >nul 2>&1
if %errorlevel% neq 0 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
set "DEST=%LOCALAPPDATA%\eGPU-Guardian"
if not exist "%DEST%" mkdir "%DEST%"
copy /Y "%~dp0eGPU-Guardian.exe" "%DEST%\" >nul
copy /Y "%~dp0eGPU-Guardian.ps1" "%DEST%\" >nul
copy /Y "%~dp0dashboard.html" "%DEST%\" >nul
copy /Y "%~dp0uninstall.bat" "%DEST%\" >nul
"%DEST%\eGPU-Guardian.exe" -install
echo.
echo [OK] eGPU Guardian installed to %DEST%
echo [OK] Dashboard: http://127.0.0.1:18765/
timeout /t 5 /nobreak >nul
