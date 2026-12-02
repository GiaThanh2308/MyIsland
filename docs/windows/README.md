# MyIsland for Windows

A notch for Windows 10/11. A slim pill at the top of your screen shows what is playing, system stats and the time. Hover it and it expands to show system and weather details, or click to open the full panel. If it pops open while you reach for browser tabs, set Settings, General, **Open on** to **Click**: then only a click on the pill opens it, and a click outside, Esc or the hotkey closes it.

## What it does (15 modules)

- **System stats:** CPU, GPU, RAM, network and battery.
- **Now playing (`Media`):** track, artwork, source picker, synced `LyricsBarMode`, and playback controls for Windows SMTC apps.
- **Smart Clipboard:** DPAPI-encrypted clipboard history for text, code, links and images, with pins, filters and Quick Paste (mouse-hold paste that suppresses password fields).
- **Weather:** the [yr.no](https://www.yr.no/en) forecast for a place you pick: now and the next days on a Home card, and the temperature in the pill and the game bar.
- **Capture & Screen Recording:** region/window/fullscreen screenshots with annotation, Mosaic blur, and pin-to-screen; H.264/AAC `.mp4` screen recording (DXGI + Media Foundation + WASAPI) with live pill indicator, plus mic and camera active indicators.
- **Notifications & Chat Pop-ups:** Zalo PC and Messenger (Chrome) pop-ups with auto-suppression of duplicate native banners, manual mute, plus CLI (`MyIsland.exe notify`), named pipe (`MyIsland.Notify`) and local HTTP with action buttons. See [docs/notifications.md](../notifications.md).
- **Search:** across clipboard, files, Office tools, notes, notifications, tabs and settings.
- **Agents:** live Claude Code, Codex and Antigravity sessions in the pill and the Agents tab: working, needs you (with 2-way approval over `MyIsland.Agents`) or done, with Claude Code token usage and estimated API cost, plus dev servers and test runners with a Stop button.
- **AI apps & Quota:** launch AI apps with `Alt+1` to `Alt+6` and see Claude Code, Codex and Antigravity quota limits.
- **Notes & Bookmarks:** unlimited quick notes with embedded images and reminder pop-ups; folder-organized bookmarks with local favicon cache.
- **File tray & Transfer (LAN & 4G):** drag files onto the notch to keep them in the tray or share two-way with your phone via embedded mobile web UI (1-tap QR scan, unlimited streaming, 6-digit PIN lock, and automatic 4G fallback via Cloudflare Tunnel / `lhr.life`).
- **Office offline (14 tools):** format conversion (`To PDF`, `Images to PDF`, `PDF to Images`, `PDF to Word`), interactive PDF Workspace (`Viewer`, `Organize`, `Annotate`), `Merge`/`Split`/`Compress` PDF, batch image convert/compress, and Word/Excel merge.
- **Volume & Pomodoro Timer:** system volume/mute card and countdown timer with Pomodoro presets on Home, pill and game bar.
- **Drop screen:** drag files onto the notch and drop them into File tray/Transfer or directly onto matching Office tools.
- **Make it yours:** the pencil in the header turns on Edit mode: drag the Home cards (`Small` / `Medium`) and the tabs into the order you like.
- **Move it aside:** drag the pill (or the open panel's header) sideways and fling it out of the way of your tabs, or carry it onto another display.
- **Game mode:** when a game or fullscreen video is running, the notch shrinks to a one-line status bar.

Turn off anything you don't use in Settings, Features. A feature that is off is never loaded and costs nothing.

## Install

Windows 10 2004 or newer, x64. Build from source or use a published standalone/self-contained `MyIsland.exe`.

Quit from the tray icon.

## First start

The first time MyIsland starts on a PC, a short welcome tour opens before anything else loads. It shows how to open the notch (hover it, or press your shortcut, which you can try and change right there), lets you pick your features, connects Weather and your coding agents if you use them, and asks about Start with Windows. Every step is optional: **Skip setup**, Esc or closing the window keeps what you chose so far and turns everything else on. Features you switch off are never loaded. Open the tour any time from Settings, About, **Show welcome tour**.

## Hotkeys

| Keys | Action |
| --- | --- |
| Ctrl+Alt+N | Open or close the panel |
| Ctrl+Alt+F | Search |
| Ctrl+Alt+G | Cycle Game mode: Auto, On, Off |
| Alt+1 to Alt+6 | Launch the AI app in that slot |
| Ctrl+Shift+S | Capture region screenshot & annotate |
| Ctrl+Shift+R | Start / stop screen recording |
| Esc | Close the panel |

Change them in Settings, Hotkeys.

## Sounds

Agent alerts, the timer and (when you turn it on in Settings, Notifications) new notifications play one of your Windows sounds. To use your own, pick an audio file (WAV, MP3, WMA, M4A, AAC or FLAC) for each in Settings, Sounds, or drop one on its row.

## Privacy and data

MyIsland runs 100% locally with no telemetry. Settings, notes, bookmarks and logs live in `%LocalAppData%\MyIsland\`. Clipboard history is encrypted with Windows DPAPI, and external file sharing is protected with a 6-digit PIN.

Settings, General, Share your setup copies your look, features, card layout, hotkeys and Game mode as one line of text, to paste on another PC. The code leaves out your name and picture, monitor, the Game mode app lists, history, app paths and tokens. Before a code is applied you see what it changes, including any feature it turns back on.

MyIsland only goes online for these optional features, all visible in Settings:

- **Claude Code usage:** it sends your local Claude Code sign-in to Anthropic's usage endpoint. That endpoint is undocumented, so it may break. Turn it off in Settings, AI.
- **Weather:** once you pick a place, it fetches that place's forecast from MET Norway (the source behind yr.no) about every 30 minutes. Searching for a place sends what you type to yr.no.
- **4G Phone Share tunnel:** when enabled in File tray & Transfer, creates a temporary tunnel via `cloudflared` / `lhr.life` protected by a 6-digit PIN.

Codex usage is read from Codex's local files. Agents changes only Claude Code's `settings.json`, Codex's `hooks.json`, or Antigravity's `hooks.json` (with a backup) when you click Connect, and its hook talks to MyIsland over a local pipe. Token counts come from the transcripts Claude Code already keeps on your PC.

## Performance

MyIsland is built to stay out of the way. Measured on Windows 11, collapsed and idle:

| | Measured | Target |
| --- | --- | --- |
| Idle CPU | 0.08% of one core | 0.1% |
| Memory | about 42 MB | under 80 MB |
| Start to visible pill | about 500 ms | 300 ms |

## Build

Requires the .NET 10 SDK.

```powershell
dotnet build MyIsland.sln -c Release -warnaserror
dotnet publish src/MyIsland/MyIsland.csproj -p:PublishProfile=win-x64                  # into dist\
dotnet publish src/MyIsland/MyIsland.csproj -p:PublishProfile=win-x64-self-contained   # into dist\self-contained\
```

`MyIsland.exe --snapshot <dir>` renders the pill in each state, every tab, Home card, settings page and welcome tour step to PNG with demo data. See [Windows development](development.md#snapshots) for the options and file names.

Run the test suites on Windows:

```powershell
dotnet run --project tests/MyIsland.WindowsTests -c Release
dotnet run --project tests/MyIsland.PhoneShareTests -c Release
dotnet run --project tests/MyIsland.OnboardingTests -c Release
```

## Contributing

Bug reports, fixes and new extensions are welcome. Each feature is a self-contained folder in `src/MyIsland/Modules/`. Start with [CONTRIBUTING.md](../../CONTRIBUTING.md) and [ARCHITECTURE.md](../../ARCHITECTURE.md).

## License

[MIT](../../LICENSE)
