@echo off
rem Double-click to list myDot's known-good versions and restore one. Works even if myDot will not start.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Rollback-MyDot.ps1" -Root "%~dp0." %*
if "%~1"=="" pause
