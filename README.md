# DeviceBatteryTray

Windows 托盘小工具，用来查看 MCHOSE A5 鼠标和 VXE V87 键盘的电量。面板是一块带真实背景模糊的深色玻璃卡片，支持拖动、刷新和透明度调节。

![面板预览](docs/preview.png)

## 功能

- 托盘常驻：左键打开/收起面板，右键菜单
- 鼠标和键盘电量、充电闪电、休眠/未连接/上次读数状态
- 真实 DWM 背景模糊（分层窗口 + 每像素 Alpha + `BLURBEHIND`）
- 面板任意位置可拖动；右上角刷新按钮读取时会旋转
- 设置面板：透明度无极调节、面板颜色（5 预设 + 自定义）、字体风格（4 预设 + 自定义），改动即时生效并记忆
- 电池图标显示当前电量填充，充电时带闪电标记

## 使用

1. 运行 `DeviceBatteryTray.exe`。
2. 图标会出现在系统托盘（可能在 `^` 溢出区）。
3. 左键打开/收起面板；右键菜单可以立即刷新、打开设置或退出。设置窗口打开时主面板保持展开供实时预览，关闭设置后自动收起。

启动参数：

| 参数 | 作用 |
| --- | --- |
| `--open` | 启动后直接展开面板 |
| `--pinned` | 面板不因失焦自动收起 |
| `--preview` | 用假数据渲染面板，不读取硬件（调界面时用） |
| `--settings` | 启动后直接打开设置窗口 |

## 编译

需要 Windows 和 .NET Framework 4.x（`csc.exe` 随框架自带）。一条命令完成编译，脚本会自行定位编译器并把 `app.ico` 嵌入可执行文件：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

默认输出到仓库根目录；也可以指定输出目录并在编译后直接运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -OutputDirectory .\bin -Run
```

需要手工调用编译器时：

```bat
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe -target:winexe -optimize ^
  -win32icon:app.ico -out:DeviceBatteryTray.exe ^
  -r:System.Windows.Forms.dll -r:System.Drawing.dll DeviceBatteryTray.cs
```

仓库只包含源码，`DeviceBatteryTray.exe` 和运行时日志通过 `.gitignore` 排除。

## 说明

- 当前针对 MCHOSE A5 和 VXE V87 的 VID/PID 与 HID 协议，接入其他设备需要修改 `DeviceReader`。
- 设置保存在 `%LOCALAPPDATA%\DeviceBatteryTray\settings.txt`（透明度、面板色、字体风格），旧版 `glass-level.txt` 首次启动时自动迁移。运行日志写在程序所在目录。日志每行带日期时间，超过 2 MB 自动轮转为 `DeviceBatteryTray.1.log`（只保留一份备份）。
- 鼠标关机或走线充电时，接收器仍在但回报 `A4`（未连接），面板显示「上次读数」或「未连接」，并按正常状态处理，不当作读取失败。
- 完全本地运行，不发送任何网络请求。
