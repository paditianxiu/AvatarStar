@echo off
setlocal
set "repo=%~dp0"
set "pde=C:\Game\AvatarStar\AvatarStar.pde"
set "backup=%repo%.tmpbuild\lobby-activities"
node "%repo%client-patches\install-expedition-level-list.mjs" install "%pde%" "%backup%\original-createroom.luac"
if errorlevel 1 goto update_failed
node "%repo%client-patches\install-expedition-lobby.mjs" install "%pde%" "%backup%\original-expedition.luac"
if errorlevel 1 goto update_failed
node "%repo%client-patches\install-battlefield-queue.mjs" install "%pde%" "%backup%\original-battlegame.luac"
if errorlevel 1 goto update_failed
call "%repo%run_game.bat"
exit /b %errorlevel%

:update_failed
echo Lobby update failed. Close AvatarStar completely before retrying.
pause
exit /b 1
