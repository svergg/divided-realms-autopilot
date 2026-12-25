@echo off
setlocal
title Divided Realms Autopilot
echo.
echo  Divided Realms Autopilot - install
echo  Close the game and stop the server first.
echo.
set "DR=%~1"
if not defined DR set /p "DR=Path of your Divided Realms folder: "
set "DR=%DR:"=%"
if not exist "%DR%\runtime\server\GameServer.dll" (
  echo.
  echo  I can't find runtime\server\GameServer.dll in "%DR%".
  echo  Use the folder that has START DIVIDED REALMS.cmd in it.
  goto end
)
if not exist "%DR%\runtime\server\scripts\Autopilot" mkdir "%DR%\runtime\server\scripts\Autopilot"
if not exist "%DR%\runtime\server\autopilot-hot\bars" mkdir "%DR%\runtime\server\autopilot-hot\bars"
copy /y "%~dp0scripts\Autopilot\AutopilotHost.cs" "%DR%\runtime\server\scripts\Autopilot\" >nul || goto failed
copy /y "%~dp0autopilot-hot\*.cs" "%DR%\runtime\server\autopilot-hot\" >nul || goto failed
copy /y "%~dp0autopilot-hot\bars\classic-icons.tsv" "%DR%\runtime\server\autopilot-hot\bars\" >nul || goto failed
echo.
echo  Done. Start the game, log in and type: /autopilot version
goto end
:failed
echo.
echo  Copying failed. Is the server still running, or the folder read-only?
:end
echo.
pause
