<div align="center">
  <img src="icon.png" width="96" alt="Z截">
  <h1>Z截 · ZJie</h1>
  <p><b>看到哪里，截到哪里 · 文字随手带走</b></p>
  <p>
    <a href="https://zhutonghuo.xyz/zj/"><img alt="官网" src="https://img.shields.io/badge/官网-zhutonghuo.xyz/zj-2563eb"></a>
    <a href="LICENSE"><img alt="License" src="https://img.shields.io/badge/License-GPL--3.0-a78bfa"></a>
    <img alt="Platform" src="https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078d4">
    <img alt=".NET" src="https://img.shields.io/badge/.NET-10%20WPF-512bd4">
  </p>
  <p>
    <b>官网与下载：<a href="https://zhutonghuo.xyz/zj/">https://zhutonghuo.xyz/zj/</a></b>
  </p>
</div>

---

Z截是一款 **Windows 原生截图工具**（C# / WPF，不依赖 Python / Electron）。按 `Ctrl+1` 秒呼出截图面板，智能算法自动锁定光标所在的窗口或上官控件；按 `G` 取消锁定后自由框选；识别文字后不弹窗，直接在图片里拖选复制；还能用文字、箭头、画笔、荧光笔随手批注。

## 功能特性

- **Ctrl+1 全局呼出**：截屏并冻结画面，全屏遮罩立即弹出，光标所在区域高亮。
- **智能区域锁定**：先由 `WindowFromPoint` 锁定光标所在顶层窗口，再用 UI Automation 逐层匹配光标下的按钮、输入框、列表项、卡片等控件，自动细化选区。找不到控件时退回窗口范围。
- **G 取消锁定**：呼出面板后按 `G` 立刻解除智能锁定，改为自由拉动框选；也可以拖动选区移动、拖八向手柄缩放、方向键微调。
- **图内选字（OCR）**：点击工具栏「识别文字」，在原图上叠加可选择文字框——不弹新窗口。拖选一段文字松手即复制，单击取词，双击复制整行。
- **批注**：矩形、椭圆、箭头、自由画笔、荧光笔、文字批注；7 种颜色、3 档粗细、撤销 / 重做。
- **一键带走**：`Enter` 或 `Ctrl+C` 复制带批注的成图到剪贴板，`Ctrl+S` 保存 PNG。
- **托盘常驻**：关闭窗口不退出，右键托盘图标可再次截图或退出。

## 快捷键

| 按键 | 作用 |
| --- | --- |
| `Ctrl+1` | 全局呼出截图面板 |
| `G` | 取消智能锁定，进入自由框选 |
| 鼠标拖动 | 框选区域 / 拖动选区 / 拖手柄缩放 |
| 方向键 | 微调选区位置 |
| `Enter` / `Ctrl+C` | 复制截图（含批注）到剪贴板 |
| `Ctrl+S` | 保存为 PNG |
| `Esc` | 取消当前工具；无进行中操作时退出截图 |

在 OCR 模式下：拖选文字松手复制；单击选中一个词；双击复制整行。

## 系统要求

- Windows 10 19041 及以上 / Windows 11，x64
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（本项目为框架依赖发布，不捆绑约 150 MB 运行时）
- OCR 使用 Windows 系统自带 `Windows.Media.Ocr`，需要系统安装对应的 OCR 语言包（简体中文 Windows 通常已包含）

## 下载

- 官方网站：**<https://zhutonghuo.xyz/zj/>**
- GitHub Releases：<https://github.com/zhutonghuo/ZJie/releases>

发布包为单文件 `ZJie.exe`（约 25.8 MB），另有 zip 压缩包（约 6.5 MB），解压后双击即用。

## 从源码构建

需要 .NET 10 SDK 与 Windows SDK 投影包 `Microsoft.Windows.SDK.NET.Ref 10.0.19041.57`（首次还原时自动获取）。

```powershell
dotnet publish ZJie.csproj -c Release -p:Platform=x64 -r win-x64 `
  --self-contained false -p:PublishSingleFile=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish
```

调试时设置环境变量 `ZJIE_DEBUG=1`，日志会输出到 `%TEMP%\ZJie_debug.log`。

## 技术栈

- C# / WPF（.NET 10，`net10.0-windows10.0.19041.0`）
- GDI `BitBlt` 虚拟屏幕截图、深色遮罩高亮
- Win32 全局热键 `RegisterHotKey` + 托盘图标
- UI Automation（`System.Windows.Automation`）识别光标下的窗口与控件
- `Windows.Media.Ocr` 离线文字识别，识别结果叠加为可选择的文字框
- 自绘的批注渲染器（`DrawingVisual` / `WriteableBitmap`）

## 目录结构

```
App.xaml(.cs)            应用入口、托盘、全局热键
WelcomeWindow.xaml(.cs)  欢迎页
OverlayWindow.xaml(.cs)  截图遮罩与全部交互
Controls/DrawingSurface  自绘绘制表面
Rendering/               批注渲染器
Services/                GDI 截图、OCR、智能区域检测、剪贴板、Win32 封装
Models/                  选区、批注、OCR 数据模型
Assets/ZJie.ico          应用图标
```

## 许可证

本项目采用 **GNU General Public License v3.0（GPL-3.0）** 开源，详见 [LICENSE](LICENSE)。

Copyright (C) 2026 烛童火
