# Contributing to MyIsland

Bug reports, fixes, documentation, and extensions are welcome. This repository is dedicated exclusively to the Windows (.NET 10, WPF, x64) MyIsland app.

## Before you start

- **Bugs:** include the Windows version and architecture, app version or commit, reproduction steps, and relevant logs (`%LocalAppData%\MyIsland\logs\myisland.log` or `crash.log`). Remove personal details, tokens, and signing/account information.
- **Small fixes:** send a focused pull request directly.
- **New extensions or larger changes:** describe the behavior and where it appears: card, tab, pill, game bar, settings, or Windows integration. Space is limited, so keep scope focused.

## Repository layout

- `src/MyIsland/`: C#/WPF Windows application (`MyIsland.exe`).
- `tests/MyIsland.*Tests/` and `tests/fixtures/`: Windows C# regression suites and test fixtures.
- `scripts/`: snapshot verification and packaging helper scripts.
- `docs/windows/`: Windows guides. [ARCHITECTURE.md](ARCHITECTURE.md) holds the Windows module contract and existing anchors.

## Build and check your change

Use Windows x64 and the .NET 10 SDK. From the repository root:

```powershell
dotnet build MyIsland.sln
dotnet build src/MyIsland/MyIsland.csproj -c Release -warnaserror
dotnet run --project tests/MyIsland.PhoneShareTests -c Release
dotnet run --project tests/MyIsland.OnboardingTests -c Release
dotnet run --project tests/MyIsland.WindowsTests -c Release
```

Follow [Windows development](docs/windows/development.md) for isolated snapshots and publishing. For UI changes, inspect PNGs, check `snapshot.txt` ends in `done`, run `node scripts/check-snapshots.mjs <dir>`, and attach the changed images. For background changes, measure before/after CPU and memory against the [hard limits](ARCHITECTURE.md#performance-rules-hard), including version, hardware, panel state, and interval. Windows features should leave a fresh `dist/MyIsland.exe`; interactive launches go through Explorer.

If packaging changes, publish both variants and run `--verify-publish` as described in [Windows development](docs/windows/development.md).

## Extensions

Windows extensions live entirely in `src/MyIsland/Modules/<Name>/`, with one entry in `ModuleList.cs`. Follow [the extension checklist](ARCHITECTURE.md#add-a-new-extension). Honor snapshot/demo mode, publish state only when it changes, and document risky shared-file needs in the pull request. Discuss new app runtime dependencies before adding them.

Secrets belong in Windows Credential Manager. Explain network requests in the relevant feature's settings and let users turn optional requests off.

## Style

Match the surrounding code and keep UI copy short and concrete. Avoid unrelated formatting changes or premature abstractions. By contributing, you agree that your work is licensed under the [MIT License](LICENSE).
