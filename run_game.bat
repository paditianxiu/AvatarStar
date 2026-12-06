@echo off
setlocal
pushd "C:\Game\AvatarStar" || exit /b 1
.\client.exe -ip 127.0.0.1 -port 9532 -token as_local_test_token -title AvatarStar -local zh_cn
set "game_exit=%errorlevel%"
popd
exit /b %game_exit%
