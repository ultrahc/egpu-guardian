@echo off
chcp 65001 >nul
net session >nul 2>&1
if %errorlevel% neq 0 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
cd /d "%~dp0"
start "eGPU Guardian" /min powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0eGPU-Guardian.ps1" -Mode Server -Interval 15
timeout /t 2 /nobreak >nul
start "" http://127.0.0.1:18765/
exit /b
