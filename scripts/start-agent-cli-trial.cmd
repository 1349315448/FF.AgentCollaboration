@echo off
setlocal
for %%I in ("%~dp0..") do set "FF_TRIAL_REPO=%%~fI"
set "FF_TRIAL_ROOT=%FF_TRIAL_REPO%\bin\agent-cli-build\trial"
set "FF_TRIAL_HOST=%FF_TRIAL_REPO%\bin\agent-cli-build\test-host\FF.AgentCollaboration.exe"
if not exist "%FF_TRIAL_HOST%" (
  echo Missing isolated test host: "%FF_TRIAL_HOST%"
  pause
  exit /b 1
)
if not exist "%FF_TRIAL_ROOT%\project" mkdir "%FF_TRIAL_ROOT%\project" || exit /b 1
if not exist "%FF_TRIAL_ROOT%\project\.git" git init --quiet "%FF_TRIAL_ROOT%\project" || exit /b 1
if not exist "%FF_TRIAL_ROOT%\profile" mkdir "%FF_TRIAL_ROOT%\profile" || exit /b 1
set "USERPROFILE=%FF_TRIAL_ROOT%\profile"
set "CODEX_HOME=%USERPROFILE%\.codex"
set "CLAUDE_CONFIG_DIR=%USERPROFILE%\.claude"
set "COPILOT_HOME=%USERPROFILE%\.copilot"
set "FF_UPDATE_ROOT="
set "FF_UPDATE_BOOT="
"%FF_TRIAL_HOST%" workbench "%FF_TRIAL_ROOT%\state" --fixed-data-dir --project "%FF_TRIAL_ROOT%\project" --loopback-only --port 0 --open-browser
