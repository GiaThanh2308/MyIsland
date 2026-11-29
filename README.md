# MyIsland

**A free, open source Dynamic Island-style notch for Windows 10/11 (.NET 10, WPF, x64).** Your music, system stats, clipboard, files, and coding agents, one hover away.

Free and MIT licensed. No account required. On Windows it idles at about 0.08% of one core and 42 MB of memory ([measurements](docs/windows/README.md#performance)).

![The MyIsland pill opening into a panel with system stats, weather, now playing, and volume](docs/images/features/overview.gif)

<sub>Recorded from the Windows app with demo data.</sub>

## Know when an agent needs you

Running several Claude Code or Codex sessions? MyIsland shows each one by title and status. When one needs you or finishes, the notch tells you and plays a sound. One click takes you back to that session.

It also lists the dev servers and test runners your agents started, including any left running after a session ended, each with a Stop button.

![The pill goes from "2 working" to "api needs you", then the Agents tab opens with every session and its status](docs/images/features/agents.gif)

## Get notified by your scripts

Post to the notch from the command line or local HTTP, add buttons, and wait for the answer. [Notification reference](docs/notifications.md).

![The pill shows a Claude Code permission request, then the Notifications tab lists it with Approve and Deny buttons, above a build and a deploy notification](docs/images/features/notifications.gif)

## Watch your AI limits

See Claude Code and Codex usage before you hit a limit, and open your AI apps with a hotkey.

![The AI tab with Claude Code and Codex usage bars and app shortcuts](docs/images/features/ai.gif)

## Never lose what you copied

Clipboard history keeps text, code, links, and images, with pins for what matters. It stays in memory unless you choose to save it.

![The Clipboard tab with a link, a code snippet, an image, and a note](docs/images/features/clipboard.gif)

## Drop files on the notch

Drag files onto the notch and choose where they go: the tray, or another device with Taildrop. Connect your phone to the same Wi-Fi and scan a QR code to move files in its browser, with no app.

![Dragged files open a drop screen, then the Files tab shows a phone transfer with a QR code](docs/images/features/files.gif)

## Find anything

One search box covers clipboard history, files, notes, notifications, tabs, and settings.

![Typing "build" in Search narrows the results to a clipboard entry and a notification](docs/images/features/search.gif)

## Control your music

See the track and control playback without switching apps. Works with apps that appear in the Windows media controls.

![The Media tab with the current track, a progress bar, and playback controls](docs/images/features/media.gif)

## Make it yours

Drag cards and tabs into your order, and turn off what you don't use. A disabled feature is never loaded. Cards include system stats, weather, notes, volume, a timer, a color picker, and GitHub contributions.

![Edit mode on the Home panel, with numbered cards ready to rearrange and resize](docs/images/features/layout.gif)

## Stay out of the way in games

When a game is in front, the notch steps aside and keeps only a slim status display.

![The pill shrinks to a one-line game bar, then returns](docs/images/features/gamemode.gif)

Press Ctrl+Alt+N to toggle the panel and Ctrl+Alt+F to search. See the [Windows guide](docs/windows/README.md) for all features and hotkeys.

## Build & Run

Windows 10 version 2004 or newer (Windows 11 primary), x64, with the .NET 10 SDK.

```powershell
dotnet build QNotch.sln -c Release
```

## Privacy

MyIsland runs 100% locally. Settings, notes, and logs stay on your computer (`%LocalAppData%\MyIsland`), and secrets go in Windows Credential Manager. Clipboard history stays in memory unless you choose to save it. Only optional user-enabled integrations (Weather, GitHub) make network requests. See [Windows privacy and data](docs/windows/README.md#privacy-and-data).

## Contributing

To work on the code, start with [CONTRIBUTING.md](CONTRIBUTING.md) and [Windows development](docs/windows/development.md) (C#/.NET 10, WPF, x64).

[ARCHITECTURE.md](ARCHITECTURE.md) covers the Windows implementation contract, [SPEC.md](SPEC.md) holds the original Windows design specification, and the [documentation index](docs/README.md) lists the rest.

## License

[MIT](LICENSE)
