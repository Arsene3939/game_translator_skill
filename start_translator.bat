@echo off
setlocal
set "ROOT=%~dp0"
set "EXE=%ROOT%bin\GameTranslator.exe"
if not exist "%EXE%" (
  echo Building GameTranslator.exe...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%build.ps1"
  if errorlevel 1 (
    echo Build failed.
    pause
    exit /b 1
  )
)
start "" "%EXE%"
endlocal
