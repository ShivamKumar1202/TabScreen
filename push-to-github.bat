@echo off
REM One-time GitHub push helper for TabScreen.
REM
REM Prerequisite: create an EMPTY repository on GitHub named "TabScreen"
REM (do not add a README/.gitignore/licence), then run this script from the
REM repository root.
REM
REM Usage:  push-to-github.bat https://github.com/<your-user>/TabScreen.git

setlocal
if "%~1"=="" (
  echo Usage: push-to-github.bat ^<remote-url^>
  echo Example: push-to-github.bat https://github.com/someone/TabScreen.git
  exit /b 1
)

git remote remove origin 2>nul
git remote add origin %~1
git branch -M main
echo Pushing main to %~1 ...
git push -u origin main
if errorlevel 1 (
  echo.
  echo Push failed. If Git prompted for credentials, sign in with a Personal
  echo Access Token (repo scope) or use GitHub Desktop. The local history is
  echo intact; re-run this script once authenticated.
  exit /b 1
)
echo Done. Repository is live at %~1
endlocal
