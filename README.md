# ClipboardManager

ClipboardManager 是一款基于 .NET 10 和 WPF 构建的现代 Windows 剪贴板管理器。

## 功能

- 保存文本和图片剪贴板历史
- 使用 Windows 本地 OCR 识别图片文字，并保留原始换行格式
- 搜索文本内容和 OCR 识别结果
- 收藏重要内容并显示收藏日期
- 使用 SQLite 在本地持久化保存数据
- 按 1 至 10 天自动清理历史记录，收藏内容永久保留
- 预览、复制、保存剪贴板图片
- 使用全局快捷键 `Alt+V` 呼出窗口，并将内容粘贴回之前的应用
- 支持开机自启和系统托盘
- 使用液态玻璃风格深色界面
- 内置阿里巴巴普惠体

## 系统要求

- Windows 10 2004 或更高版本
- 如需 OCR，请安装目标语言对应的 Windows OCR 语言包

发布页提供的 `win-x64` 版本为自包含单文件程序，无需另外安装 .NET。

## 使用方法

1. 从 [Releases](https://github.com/kkkkkc123/ClipboardManager/releases) 下载最新的 Windows x64 压缩包。
2. 解压后运行 `ClipboardManager.exe`。
3. 复制文本或图片后，使用 `Alt+V` 查看剪贴板历史。

应用数据保存在：

`%LOCALAPPDATA%\ClipboardManager`

剪贴板图片和 OCR 处理均保留在本机。

## 构建

```powershell
dotnet build .\ClipboardManager\ClipboardManager.csproj -c Release
```

## 发布

```powershell
dotnet publish .\ClipboardManager\ClipboardManager.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o .\publish\ClipboardManager-win-x64
```

## 作者

[@kkkkkc123](https://github.com/kkkkkc123)

## 许可证

ClipboardManager 使用 [MIT 许可证](LICENSE)。

内置阿里巴巴普惠体使用 Apache License 2.0，详情见
[第三方声明](THIRD_PARTY_NOTICES.md)。
