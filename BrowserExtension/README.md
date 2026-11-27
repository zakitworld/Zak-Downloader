# Zak Downloader for Chrome, Edge and Brave

1. Open `chrome://extensions`, `edge://extensions`, or `brave://extensions`. Enable **Developer mode**, choose **Load unpacked**, and select this `BrowserExtension` folder.
2. Copy the extension ID from its details card. Repeat for each browser profile that will use the integration.
3. Publish the native host from the solution directory with the .NET 10 SDK. Use `win-arm64` on ARM64 or `win-x86` on x86.

   ```powershell
   dotnet publish DownloadManager.NativeHost/DownloadManager.NativeHost.csproj -c Release -r win-x64 --self-contained false
   ```

   Keep the published folder together in a permanent location and install the matching .NET 10 runtime. For a host that carries its own runtime, publish with `--self-contained true`.
4. Launch the packaged WinUI app. In **Settings**, paste the full path to the published `DownloadManager.NativeHost.exe` and enter the extension IDs separated by commas. Click **Register Chrome, Edge and Brave**. The app writes `%LocalAppData%\WinUIDownloadManager\com.custom.downloadmanager.json` with those IDs in `allowed_origins` and registers it for your Windows user. Repeat registration if the executable or any extension ID changes.
5. Open the extension popup. With the desktop app open or in the tray, its status should say **App connected**. Turn on interception and adjust the file extensions. The desktop app prompts by default. Use **Start browser downloads automatically** in its settings to start ordinary downloads without a prompt. Adaptive media opens the quality dialog.

The browser pauses a matching download while waiting for desktop acceptance. It cancels and clears the browser item after acceptance, or resumes it if the app cannot accept it. Closing the desktop window keeps the bridge and transfers running. Use **Exit Zak Downloader** from the tray menu to quit. A later handoff launches the installed package again.

The popup groups detected media by video title. Select **Save MP4** for an HLS or DASH stream, or use **Download Video** on the page. The desktop dialog offers available quality options and assembles the selected stream into an MP4. You can paste a manifest link into Add URL and select **Check stream qualities**.

Install FFmpeg on PATH, set its full executable path in desktop **Settings**, or place a standalone build at `DownloadManager.App/Assets/Tools/ffmpeg.exe` before building the app. Adaptive downloads support completed HLS playlists, including AES-128 identity keys, and clear single-period DASH MP4 representations. Live streams, DRM, and HLS discontinuities require a different capture workflow.

For detected manifest URLs, the extension forwards the headers observed on the browser request. The desktop keeps them in memory and limits sensitive adaptive headers to the manifest origin, including segment and AES-128 key requests. Private tabs are excluded. Authenticated downloads can require a new browser handoff after a full app restart.

