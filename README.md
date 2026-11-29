# Zak Downloader

Zak Downloader is a Windows 11 download manager built with C# and WinUI 3. It supports parallel HTTP downloads, browser handoff from Chrome, Edge, and Brave, and remuxing completed HLS and DASH streams to MP4 with FFmpeg.

## Build and run

Use Windows 11, a .NET SDK that supports targeting .NET 10, and Visual Studio with WinUI 3 and MSIX packaging tools. The desktop app and core target .NET 8. The browser native host targets .NET 10.

From the repository root, build the x64 solution:

```powershell
dotnet build "Zak Downloader.slnx" -p:Platform=x64
```

To launch the app in Visual Studio, open `Zak Downloader.slnx`, set `DownloadManager.App` as the startup project, select **x64** and the **Zak Downloader (Package)** launch profile, then press **F5**.

To create a local debug MSIX:

```powershell
dotnet build "Zak Downloader.slnx" -p:Platform=x64 -p:GenerateAppxPackageOnBuild=true -p:AppxBundle=Never
```

The package appears under `DownloadManager.App/AppPackages/`. The project generates an unsigned package by default. Sign it with a certificate trusted by the destination machine before installing it.

## Share a self-contained Windows build

Publish each executable for Windows 11 x64:

```powershell
dotnet publish DownloadManager.App/DownloadManager.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:ZakXcopy=true -o "artifacts/Zak-Downloader-x64/Zak Downloader"
dotnet publish DownloadManager.NativeHost/DownloadManager.NativeHost.csproj -c Release -r win-x64 --self-contained true -o "artifacts/Zak-Downloader-x64/Zak Downloader/BrowserNativeHost"
```

Copy `BrowserExtension` into the published folder if you want to include optional browser integration. Zip the entire **Zak Downloader** folder. Recipients should extract it to a permanent location and run `DownloadManager.App.exe` from that folder. Keep its DLLs, resources, and subfolders together. This build bundles .NET and the Windows App SDK. It stores desktop settings and download history under `%LOCALAPPDATA%\ZakDownloader\Desktop`.

## Download files and media

- Select **Add URL**, paste an HTTP or HTTPS link, and choose **Start now** or **Add to queue**. The engine uses parallel ranges where supported and falls back to a single stream. SQLite checkpoints preserve resumable progress across app restarts.
- For HLS or DASH, paste the manifest link and select **Check stream qualities**. Choose a quality when several are available. The app downloads the selected segments and uses FFmpeg to stream-copy them into an MP4.
- Install FFmpeg on `PATH`, set its full executable path in **Settings**, or place a standalone build at `DownloadManager.App/Assets/Tools/ffmpeg.exe` before building. FFmpeg is required for adaptive media downloads.
- Closing the window leaves downloads running in the system tray. Use **Exit Zak Downloader** from the tray menu to quit.

Adaptive downloads support completed HLS playlists with clear or AES-128 segments and clear single-period DASH MP4 streams. Live streams, DRM, and HLS playlists with discontinuities are unsupported.

## Browser integration

Publish the native host, load the unpacked extension, and register the extension ID in the desktop app’s **Settings**. The [browser setup guide](BrowserExtension/README.md) walks through these steps. The extension can hand off matching downloads and offers **Save MP4** for detected adaptive media.

## Project layout

| Component | Purpose |
| --- | --- |
| [DownloadManager.App](DownloadManager.App/) | Packaged WinUI 3 desktop app, tray controls, and named-pipe server |
| [DownloadManager.Core](DownloadManager.Core/) | HTTP downloads, SQLite checkpoints, adaptive stream parsing, and FFmpeg remuxing |
| [DownloadManager.NativeHost](DownloadManager.NativeHost/) | Chromium Native Messaging bridge |
| [BrowserExtension](BrowserExtension/) | Manifest V3 extension for Chrome, Edge, and Brave |
