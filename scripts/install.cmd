@echo off
rem Lets "scripts\install" run from cmd or PowerShell without an execution-policy prompt.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
