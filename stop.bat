@echo off
chcp 65001 >nul
powershell -NoProfile -Command "try { Invoke-RestMethod -Uri 'http://127.0.0.1:18765/api/shutdown' -Method Post | Out-Null; Write-Host 'eGPU Guardian stopped.' } catch { Write-Host 'Guardian not running.' }"
timeout /t 2 /nobreak >nul
