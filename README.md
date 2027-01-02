<div align="center">
  <img src="icon.png" width="96" alt="Z截">
  <h1>Z截 · ZJie</h1>
  <p><b>看到哪里，截到哪里 · 文字随手带走</b></p>
  <p>
    <a href="https://zhutonghuo.xyz/zj/"><img alt="官网" src="https://img.shields.io/badge/官网-zhutonghuo.xyz/zj-2563eb"></a>
    <a href="LICENSE"><img alt="License" src="https://img.shields.io/badge/License-GPL--3.0-a78bfa"></a>
    <img alt="Platform" src="https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078d4">
    <img alt=".NET" src="https://img.shields.io/badge/.NET-10%20WPF-512bd4">
    <img alt="Version" src="https://img.shields.io/badge/version-v1.8.4-2563eb">
  </p>
  <p>
    <b>官网与下载：<a href="https://zhutonghuo.xyz/zj/">https://zhutonghuo.xyz/zj/</a></b>
  </p>
</div>

---

Z截是一款 **Windows 原生截图工具**（C# / WPF，不依赖 Python / Electron）。按 `Ctrl+1` 秒呼出截图面板，光标悬停即出现虚线候选框（能识别到按钮等控件时贴合控件，否则退回鼠标所在的窗口），**左键点击才确认**；按 `G` 取消锁定后自由框选，松手才弹出工具栏；识别文字后不弹窗，直接在图片里拖选文字（可跨段多选），再按 `Ctrl+C` 或右键菜单复制；还能用文字、箭头、画笔、荧光笔随手批注。呼出快捷键可在欢迎页自定义，也能开关开机自启动。

## 功能特性

- **全局呼出（默认 `Ctrl+1`）**：截屏并冻结画面，全屏遮罩立即弹出，光标所在区域高亮。快捷键可在欢迎页录制修改，立即生效并持久化。
- **悬停预览 · 左键确认**：呼出后光标悬停，蓝色虚线候选框（淡蓝底、无手柄）实时跟随，角标显示 `候选选区 · 左键确认 / G 自由框选`。能识别到按钮、列表项、链接等控件时贴合控件，否则退回鼠标所在的窗口；<b>Electron / Chromium 应用（如 WorkBuddy、浏览器页面）的按钮也能识别</b>，读不到无障碍树的软件自然退回整窗、不强行破解。候选区域切换时带 170ms 缓动过渡动画。移动即换候选，候选阶段只显示虚线框与尺寸角标，**不显示工具栏**。**左键在候选框内点一下才正式确认**：虚线变实线蓝框、出现 8 个手柄、弹出工具栏并提示已确认，之后不再跟随悬停，可拖动、缩放、批注或 OCR。
- **候选探测**：由于全屏遮罩会挡住 `WindowFromPoint`，改用 `EnumWindows` 按 Z 序找光标下窗口（跳过自身、透明、工具窗、最小化与 cloaked 窗口，桌面/任务栏等 shell 类回落为工作区）。随后在后台用 **COM `IUIAutomation.FindAllBuildCache`** 一次性批量读取整窗控件树（比逐节点属性查询快很多，兼容 Electron / Chromium、UWP、资源管理器），缓存 16 个窗口并按需刷新（完整窗口 5 秒，稀疏结果 1 秒）。打开遮罩前预先发起构建，遮罩使用 WPF 分层窗口，**避免 Electron / XAML 因遮挡而折叠无障碍树**；遮挡导致的极稀疏结果不会覆盖已有好地图。鼠标移动时只做内存命中测试：优先取光标下面积最小的可交互控件（按钮 / 列表项 / 链接 / 菜单项 / 标签页等），其次取最小容器，空白处 260ms 后才退回整窗；候选变化用 170ms ease-out 动画平滑过渡。窗口枚举不再排除 `WS_EX_TOOLWINDOW`，兼容 Qt 小工具、任务栏和桌面辅助程序；控件尺寸阈值适配传统 Win32 工具栏的小图标按钮。
- **G 取消锁定，自由框选**：候选态或已确认后按 `G` 立刻解除锁定，改为自由拉动框选；拖动过程中只显示尺寸气泡，**松开鼠标后才弹出工具菜单**。之后可拖动选区移动、拖八向手柄缩放、方向键逐像素微调。
- **图内选字（OCR）**：点击工具栏「识别文字」，在原图上叠加按句合并的文字框——不弹新窗口。按住拖选文字、松开后仅选中高亮，**不会自动复制**；之后按 `Ctrl+C`（或选区上右键 → 复制）才会写入剪贴板。单击选中一段，双击选中整行；不同段也能一次拖选、按顺序拼接复制；识别按钮上方悬浮「段间换行」胶囊，勾选后跨段复制自动换行。鼠标只在文字上变成文本光标，工具栏或无字区域保持箭头。识别使用 Windows 自带离线 OCR，图片不出本机。
- **批注**：矩形、椭圆、箭头、自由画笔、荧光笔、文字批注；7 种颜色、3 档粗细、撤销 / 重做。文字批注支持中文输入法，其余状态自动屏蔽输入法，单键快捷键不被输入法拦截。
- **一键带走**：`Enter` 或 `Ctrl+C` 复制带批注的成图到剪贴板，`Ctrl+S` 保存 PNG。
- **复制后二次编辑**：复制或导出图片后，右下角弹出自绘通知卡片（缩略图 + 点击继续编辑），点击即可打开图片编辑窗口，继续使用工具栏批注、识别文字、裁剪选区，或再次复制 / 导出；不再经过 Windows 通知中心抢焦点。
- **自动保存图片到内存**：欢迎页「自动保存图片到内存」开关（默认开启）。截图状态下**左键确认候选区**或**自由框选松手**时，当前选区立即存入程序内存（仅保留最近 12 张，不写硬盘，关闭程序或关机即消失）。欢迎页显示本次运行的缩略图条，点击任意缩略图可再次打开图片编辑窗口，缩略图右上角「×」可单独删除某一张；关闭开关即停止自动保存，已存的截图仍保留到本次程序结束。
- **托盘常驻**：关闭窗口不退出，右键托盘图标可再次打开欢迎页、再次截图或退出。
- **自定义快捷键**：欢迎页点击快捷键按钮后直接按下新组合键即可录制；支持 `Ctrl / Alt / Shift / Win` 搭配字母 A–Z、数字 0–9 或 F1–F12。被其他程序占用时会提示并保留原热键，配置保存在 `%APPDATA%\ZJie\settings.json`。
- **开机自启动开关**：欢迎页一键开关；开启后写入当前用户启动项 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 的 `ZJie` 值（`"ZJie.exe" --silent`），登录后静默驻留托盘、不弹欢迎页，无需管理员权限。

## 快捷键

| 按键 | 作用 |
| --- | --- |
| `Ctrl+1` | 全局呼出截图面板（默认值，可在欢迎页自定义） |
| 左键点击候选框 | 确认当前候选选区，变为实线框并显示 8 个手柄 |
| `G` | 取消锁定（候选或已确认），进入自由框选 |
| 右键 | OCR 模式下在选区上打开菜单：复制 / 全选 |
| 鼠标拖动 | 框选区域 / 拖动选区 / 拖手柄缩放（自由框选松手后才出工具栏） |
| 方向键 | 微调选区位置（`Shift` + 方向键 10 像素） |
| `Enter` / `Ctrl+C` | 复制截图（含批注）到剪贴板 |
| `Ctrl+S` | 保存为 PNG |
| `Esc` | 取消当前工具；无进行中操作时退出截图 |
| `V` `R` `O` `A` `P` `M` `T` `F` | 选择工具 / 矩形 / 椭圆 / 箭头 / 画笔 / 荧光笔 / 文字 / 识别文字 |
| `N` | OCR 模式下切换「段间换行」 |

在 OCR 模式下：拖选文字松手后仅选中（不会自动复制，可跨段多选并按顺序拼接）；单击选中一段；双击选中整行；`Ctrl+C` 复制当前选中的文字，或在选区上右键打开菜单点「复制」/「全选」；按 `N` 或点击「识别文字」按钮上方悬浮的胶囊切换段间换行。

## 系统要求

- Windows 10 19041 及以上 / Windows 11，x64
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（本项目为框架依赖发布，不捆绑约 150 MB 运行时）
- OCR 使用 Windows 系统自带 `Windows.Media.Ocr`，需要系统安装对应的 OCR 语言包（简体中文 Windows 通常已包含）

## 下载

- 官方网站：**<https://zhutonghuo.xyz/zj/>**
- GitHub Releases：<https://github.com/zhutonghuo/ZJie/releases>

最新 v1.8.4 发布包为单文件 `ZJie.exe`（约 25.9 MB），另有 zip 压缩包（约 6.6 MB），解压后双击即用。旧版 v1.8.3、v1.8.2、v1.8.1、v1.8.0、v1.7.1、v1.7.0、v1.6.3、v1.6.2、v1.6.1、v1.6.0、v1.5.1、v1.5.0、v1.4.0、v1.3.0、v1.2.1、v1.2.0、v1.1.1、v1.1.0 与 v1.0.0 仍保留在 Releases。

## 从源码构建

需要 .NET 10 SDK 与 Windows SDK 投影包 `Microsoft.Windows.SDK.NET.Ref 10.0.19041.57`（首次还原时自动获取）。

```powershell
dotnet publish ZJie.csproj -c Release -p:Platform=x64 -r win-x64 `
  --self-contained false -p:PublishSingleFile=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish
```

调试时设置环境变量 `ZJIE_DEBUG=1`，日志会输出到 `%TEMP%\ZJie_debug.log`。配置文件位于 `%APPDATA%\ZJie\settings.json`。

## 技术栈

- C# / WPF（.NET 10，`net10.0-windows10.0.19041.0`）
- GDI `BitBlt` 虚拟屏幕截图、深色遮罩高亮
- Win32 全局热键 `RegisterHotKey` + 托盘图标，支持运行时换绑
- `System.Text.Json` 持久化设置；`HKCU\...\Run` 开机自启
- Win32 `EnumWindows` Z 序枚举 + COM `IUIAutomation.FindAllBuildCache` 批量读取控件树（Interop.UIAutomationClient）识别光标下的窗口与控件；分层遮罩窗口避免 Electron / XAML 遮挡降级
- `Windows.Media.Ocr` 离线文字识别，识别结果叠加为可选择的文字框
- 自绘的批注渲染器（`DrawingVisual` / `WriteableBitmap`）

## 目录结构

```
App.xaml(.cs)            应用入口、托盘、全局热键、设置与自启协调
WelcomeWindow.xaml(.cs)  欢迎页、快捷键录制、开机自启开关
OverlayWindow.xaml(.cs)  截图遮罩与全部交互
Controls/DrawingSurface  自绘绘制表面
Rendering/               批注渲染器
Services/                GDI 截图、OCR、智能区域检测、剪贴板、Win32 封装
  AppSettings.cs         设置读写（%APPDATA%\ZJie\settings.json）
  AutoStartService.cs    开机自启动注册表项管理
  HotkeyUtil.cs          热键格式与合法性校验
Models/                  选区、批注、OCR 数据模型
Assets/ZJie.ico          应用图标
```

## 许可证

本项目采用 **GNU General Public License v3.0（GPL-3.0）** 开源，详见 [LICENSE](LICENSE)。

Copyright (C) 2026 烛童火
