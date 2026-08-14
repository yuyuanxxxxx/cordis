# Cordis Desktop

A Windows desktop wrapper for the **DeepSeek Harness Web UI** (`dsh web`) — the
agent harness GUI that is also reachable at `http://127.0.0.1:3080`. It embeds
the web client in a native WebView2 window, starts the `dsh web` server from the
local repository checkout when it is not already running, and installs a desktop
shortcut.

## Requirements

- Windows 10/11 with the [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)
  (preinstalled on current Windows 11; the app can also open in your default
  browser if WebView2 is unavailable)
- Node.js (tested with v22; found on `PATH`, or at `C:\nvm4w\nodejs\node.exe`)
- The `deepseek-harness` repository checkout (default `D:\cordis2\deepseek-harness`,
  auto-detected as `..\..\deepseek-harness` relative to the app folder, and
  configurable in **设置 / Settings**)
- A DeepSeek API key configured inside the GUI (**Settings → Models**) before the
  first task — same as using the web UI in a browser

## Install

Run once:

```powershell
cd D:\cordis2\cordis-desktop
.\setup.ps1
```

This compiles `src\Program.cs` into `dist\Cordis Desktop.exe` (Roslyn `csc`,
targeting .NET Framework 4.8 — no .NET SDK needed), copies the WebView2 DLLs,
writes `dist\settings.json` on first run, and creates
`Desktop\Cordis Desktop.lnk`.

## Usage

Double-click **Cordis Desktop** on the desktop (or `dist\Cordis Desktop.exe`).

The app:

1. checks whether `http://127.0.0.1:3080` already answers — if a `dsh web`
   server is running (for example the one started by the harness itself), it
   attaches to it;
2. otherwise starts `node --import tsx/esm apps/cli/src/bin.ts web` in the
   repository checkout, waits for the UI, and stops that server when the window
   closes (toggle: **退出时停止服务器 / stop server on exit**);
3. loads the GUI in an embedded WebView2 window.

### Theme coordination

The native chrome (title bar, toolbar, status pill) follows the web UI's
Appearance setting — **浅色 / 深色 / 跟随系统**. The desktop app reads the
durable preference the server embeds in the index page before first paint, and
then mirrors the page's resolved theme live through an injected bridge
(`<body data-ds-dark-theme>` + `MutationObserver` → `postMessage`), so switching
themes in **设置 → Appearance** re-themes the window immediately. In
**跟随系统** mode both the page and the chrome track the OS scheme together.

Toolbar:

| Button | Action |
| --- | --- |
| 刷新 | Reload the embedded page |
| 在浏览器打开 | Open the same UI in your default browser |
| 创建桌面快捷方式 | Create/recreate the desktop shortcut |
| 设置 | Change the repository path |

Extra CLI flag: `Cordis Desktop.exe --create-shortcut` creates the desktop
shortcut and exits (used by `setup.ps1`).

## Build from source

```powershell
cd D:\cordis2\cordis-desktop
.\setup.ps1 -SkipBuild   # copy DLLs + fix shortcut only
.\setup.ps1 -NoShortcut  # build without touching the shortcut
```

If `lib\webview2\` is empty, `setup.ps1` downloads the latest stable
`Microsoft.Web.WebView2` package from NuGet and extracts:

- `lib\net462\Microsoft.Web.WebView2.Core.dll`
- `lib\net462\Microsoft.Web.WebView2.WinForms.dll`
- `runtimes\win-x64\native\WebView2Loader.dll`

Manual compile (what `setup.ps1` runs):

```powershell
$csc = "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"
$fw  = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
& $csc -nologo -target:winexe -platform:x64 -optimize+ -codepage:65001 `
  "-win32icon:build\app.ico" "-out:dist\Cordis Desktop.exe" src\Program.cs `
  "-r:$fw\System.dll" "-r:$fw\System.Core.dll" "-r:$fw\System.Drawing.dll" `
  "-r:$fw\System.Windows.Forms.dll" "-r:$fw\System.Web.Extensions.dll" `
  "-r:$fw\System.Xml.dll" "-r:lib\webview2\Microsoft.Web.WebView2.Core.dll" `
  "-r:lib\webview2\Microsoft.Web.WebView2.WinForms.dll"
```

## Layout

```
cordis-desktop/
  src/Program.cs          the application (WinForms + WebView2)
  build/                  build-time inputs: app.ico (whale), whale-render.svg,
                          whale-256.png, make-ico.cs (PNG→ICO converter)
  lib/webview2/           WebView2 SDK assemblies (build inputs)
  dist/                   built app: Cordis Desktop.exe + WebView2 DLLs + settings.json
  setup.ps1               build + install + desktop shortcut
```

The app icon is the official DeepSeek whale, taken from the repository's
`website/public/favicon.svg`, rendered black on transparent and packed into a
multi-size `.ico` (16–256 px). To regenerate: edit `build/whale-render.svg`
(black fill + viewBox margin), screenshot it with headless Edge to
`whale-256.png`, run `build/make-ico.cs` to rebuild `app.ico`, then re-run
`setup.ps1`.

State the app keeps under `%LOCALAPPDATA%\CordisDesktop\`: `server.log` (the
`dsh web` output when the app started the server), `WebView2\` (embedded browser
profile), and `crash.log`. `dist\settings.json` holds the repository path, port
(default 3080), stop-on-exit preference, and shortcut-prompt state.

## Troubleshooting

- **未找到 Node.js** — install Node.js or add it to `PATH`; the app also probes
  `C:\nvm4w\nodejs\node.exe` and `C:\Program Files\nodejs\node.exe`.
- **服务器启动超时** — open **设置**, point the repository path at the checkout
  containing `apps\cli\src\bin.ts`, then relaunch; the failure dialog shows the
  server log tail.
- **Port 3080 already occupied by another program** — stop that program; `dsh web`
  defaults to 3080. Change the port by editing `Port` in `dist\settings.json`
  (the app polls that port and the server must listen on it).
- **WebView2 missing** — the app falls back to your default browser.
- **No model configured** — configure a DeepSeek API key in **Settings → Models**
  inside the GUI, as with the browser version.

## Uninstall

Delete `Desktop\Cordis Desktop.lnk`, the `D:\cordis2\cordis-desktop` folder, and
`%LOCALAPPDATA%\CordisDesktop` (logs + browser profile). The `dsh` server itself
lives in the repository checkout and is unaffected.

## License

MIT — see `LICENSE` in the repository checkout.
