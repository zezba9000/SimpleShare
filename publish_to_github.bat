@echo off
setlocal
set "tool=%~dp0..\SimpleUpdate\tools\publish.py"
if defined SIMPLEUPDATE_PYTHON goto custom
where py >nul 2>nul
if errorlevel 1 goto python3
py -3 "%tool%" SimpleShare "%~dp0." %*
exit /b %errorlevel%
:python3
python3 "%tool%" SimpleShare "%~dp0." %*
exit /b %errorlevel%
:custom
"%SIMPLEUPDATE_PYTHON%" "%tool%" SimpleShare "%~dp0." %*
exit /b %errorlevel%
