# ClipboardManager

A modern clipboard manager for Windows, built with .NET 10 and WPF.

## Features

- Text and image clipboard history
- Local Windows OCR with selectable recognition results
- Favorites with persistent dates
- SQLite storage across restarts
- Automatic cleanup from 1 to 10 days; favorites are kept permanently
- Image preview, copy, save, and OCR
- Search across text and OCR results
- Global `Alt+V` shortcut with automatic paste back to the previous app
- System tray support
- Liquid-glass inspired dark interface
- Embedded Alibaba PuHuiTi font

## Requirements

- Windows 10 version 2004 or newer
- Windows OCR language pack for the languages you want to recognize

The published `win-x64` build is self-contained and does not require a
separate .NET installation.

## Build

```powershell
dotnet build .\ClipboardManager\ClipboardManager.csproj -c Release
```

## Publish

```powershell
dotnet publish .\ClipboardManager\ClipboardManager.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o .\publish\win-x64
```

## Data

Application data is stored locally in:

`%LOCALAPPDATA%\ClipboardManager`

Clipboard images and OCR processing remain on the local computer.

## Author

[@kkkkkc123](https://github.com/kkkkkc123)

## License

ClipboardManager is licensed under the [MIT License](LICENSE).

The bundled Alibaba PuHuiTi font has its own Apache 2.0 license. See
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
