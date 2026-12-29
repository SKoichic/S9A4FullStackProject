@echo off
setlocal
rem The repository build entry passes an explicit staging directory.
if "%~1"=="" (
  echo Usage: build.cmd ^<output-directory^> [client-only^|plugin-only]
  exit /b 2
)
call "%~dp0build_shortcuts.cmd" "%~1" %2
exit /b %errorlevel%
