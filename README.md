# DeviceBatteryTray

Windows 托盘小工具，用来查看 MCHOSE A5 鼠标和 VXE V87 键盘的电量。面板是一块带真实背景模糊的深色玻璃卡片，支持拖动、刷新和透明度调节。

![面板预览](docs/preview.png)

## 功能

- 托盘常驻：左键打开/收起面板，右键菜单
- 鼠标和键盘电量、充电闪电、休眠/未连接/上次读数状态
- 真实 DWM 背景模糊（分层窗口 + 每像素 Alpha + `BLURBEHIND`）
- 面板任意位置可拖动；右上角刷新按钮读取时会旋转
- 毛玻璃透明度四档：极透 / 通透 / 标准 / 厚重，并记忆上次选择
- 电池图标显示当前电量填充，充电时带闪电标记

## 使用

1. 运行 `DeviceBatteryTray.exe`。
2. 图标会出现在系统托盘（可能在 `^` 溢出区）。
3. 左键打开/收起面板；右键菜单可以立即刷新、调整毛玻璃透明度或退出。

## 编译

需要 Windows 和 .NET Framework 4.x 自带的 `csc.exe`：

```bat
csc -target:winexe -optimize -win32icon:app.ico -out:DeviceBatteryTray.exe ^
  -r:System.Windows.Forms.dll -r:System.Drawing.dll DeviceBatteryTray.cs
```

仓库只包含源码，`DeviceBatteryTray.exe` 和运行时日志通过 `.gitignore` 排除。

## 说明

- 当前针对 MCHOSE A5 和 VXE V87 的 VID/PID 与 HID 协议，接入其他设备需要修改 `DeviceReader`。
- 设置保存在 `%LOCALAPPDATA%\DeviceBatteryTray\`，运行日志写在程序所在目录。
- 完全本地运行，不发送任何网络请求。
