# AvatarStar Android

ARM 安卓客户端用 Cocos2d-x 4.0 显示原版 PDE Lua 创建的界面。PDE 专用 Lua VM 执行原版脚本，兼容层将控件、贴图和字体图集交给 Cocos 场景。对局地图、骨骼动画和角色装备在同一 OpenGL 上下文绘制，再由 Cocos 叠加 HUD。x86_64 模拟器沿用 Canvas 渲染。

现有回归覆盖登录、选角、大厅、练习房、对局地图及操作。快速匹配、房间聊天、邀请和踢人仍待补齐服务端与客户端的接口。登录沿用 `as_launcher` 的认证协议。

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

使用 JDK 17 或 21、Android SDK 36、NDK `28.2.13676358` 和 CMake 3.22.1。在 `android-client` 目录中运行以下命令。首次构建会获取固定版本的 Cocos2d-x 和预编译依赖。

```powershell
.\setup-cocos.ps1
.\gradlew.bat :app:assembleDebug
```

APK 输出在 `app/build/outputs/apk/debug/app-debug.apk`。

## 真机验证

安装测试 APK 后运行下列命令。测试读取设备上的四个 PDE，使用本地账号和角色数据模拟游戏服回包。ARM 真机测试会读取 Cocos 的 GLES 输出，检查原版登录贴图和对局地图是否渲染。

```powershell
.\gradlew.bat :app:assembleDebugAndroidTest :app:lintDebug
adb install -r app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
adb shell am instrument -w org.avatarstar.android.test/org.avatarstar.android.PdeSmoke
adb shell am instrument -w -e resume true org.avatarstar.android.test/org.avatarstar.android.PdeSmoke
```

## 兼容实现

- 参考大冲锋客户端的 `tools/tc/core/io/filePack.cpp`，使用 4 KiB 簇、目录和 FAT 读取 PDE，再按资源类型解压 `.cache`。资源查找的优先级从高到低为中文包、服装包、角色包和主包。
- AvatarStar 的 `.lua` 代码使用 `0x51` 文件头、带环境寄存器的函数原型和独立的 upvalue 描述。运行时来自 Lua 官方源码的早期 5.2 开发快照 `0ac3d07ea64ce4bcb8b935fb80fbb2b72d6b8f43`，安卓移植用 32 位长度读取游戏的二进制字符串，并对接 PDE 脚本加载。源码快照和许可各自保存在 `third_party/` 和 `app/src/main/assets/Lua-LICENSE.txt`。
