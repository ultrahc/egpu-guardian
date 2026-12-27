@echo off
chcp 65001 >nul
net session >nul 2>&1
if %errorlevel% neq 0 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
"%~dp0eGPU-Guardian.exe" -uninstall
echo [OK] eGPU Guardian uninstalled.
timeout /t 3 /nobreak >nul
