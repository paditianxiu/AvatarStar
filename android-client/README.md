# AvatarStar Android

安卓客户端从原始 PDE 按需读取资源，在同一个 Lua VM 里执行登录、选角和大厅脚本。Canvas 绘制 Lua 创建的原版控件，OpenGL ES 绘制 PDE 角色网格，并读取包内骨骼、待机动画和服装色区纹理。登录沿用 `as_launcher` 的认证协议，选角脚本收到游戏服的进入大厅确认后执行原版 `state_lobby.lua`。

目前验证到大厅首屏。角色预览使用原版待机骨骼动画、脸部表情贴图的默认帧和简化光照。房间和战斗地图仍待移植验证。

## 安装与资源

把以下四个文件放到设备的 `/storage/emulated/0/Download/AvatarStar-Android/`。目录和文件名按下方填写。

```text
AvatarStar.pde
AvatarStar_actors.pde
AvatarStar_costumes.pde
AvatarStar_zh_cn.pde
```

安装 APK 后启动 AvatarStar，按提示在系统设置里授权文件访问。授权后启动时直接读取固定目录。如果缺少某个包，应用会列出文件名。APK 内含 Lua 运行时，游戏资源随原始 PDE 提供。

## 构建

使用 JDK 17 或 21、Android SDK 36、NDK `28.2.13676358` 和 CMake 3.22.1。在 `android-client` 目录中运行以下命令。

```powershell
.\gradlew.bat :app:assembleDebug
```

APK 输出在 `app/build/outputs/apk/debug/app-debug.apk`。

## 真机验证

安装测试 APK 后运行下列命令。测试读取设备上的四个 PDE，使用本地账号和角色数据模拟游戏服回包，检查原版选角和大厅脚本、动画网格与贴图控件。

```powershell
.\gradlew.bat :app:assembleDebugAndroidTest :app:lintDebug
adb install -r app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
adb shell am instrument -w org.avatarstar.android.test/org.avatarstar.android.PdeSmoke
```

## 兼容实现

- 参考大冲锋客户端的 `tools/tc/core/io/filePack.cpp`，使用 4 KiB 簇、目录和 FAT 读取 PDE，再按资源类型解压 `.cache`。资源查找的优先级从高到低为中文包、服装包、角色包和主包。
- AvatarStar 的 `.lua` 代码使用 `0x51` 文件头、带环境寄存器的函数原型和独立的 upvalue 描述。运行时来自 Lua 官方源码的早期 5.2 开发快照 `0ac3d07ea64ce4bcb8b935fb80fbb2b72d6b8f43`，安卓移植用 32 位长度读取游戏的二进制字符串，并对接 PDE 脚本加载。源码快照和许可各自保存在 `third_party/` 和 `app/src/main/assets/Lua-LICENSE.txt`。
