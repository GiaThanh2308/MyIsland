# Agent instructions

> **Windows-only independent branch:** This repository is an independent development branch exclusively for **Windows 10/11 (.NET 10, WPF, x64)**. Prioritize runtime speed, low idle resource usage, and smooth WPF UI/animations. Feel free to customize and evolve WPF modules independently without matching or checking against macOS or any cross-platform UI contract.

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the Windows implementation contract and performance rules. See [CONTRIBUTING.md](CONTRIBUTING.md) for build and test commands and [docs/releases.md](docs/releases.md) before changing packaging or publishing.

## Workspace layout and instructions

- Windows app and tests: `MyIsland.sln`, `src/MyIsland/`, and `tests/MyIsland.*Tests/`. Follow [the Windows agent instructions](src/MyIsland/AGENTS.md), including the publish and Explorer-launch rules, for work in any of these paths or on Windows packaging.
- Windows release and snapshot scripts: `scripts/` (`check-snapshots.mjs`, `release-policy.mjs`, `publish-release.mjs`, `package-managers.mjs`, `winget-submit.mjs`). Keep existing Windows release asset names (`MyIsland.exe`, `MyIsland-self-contained.zip`) and the single-exe ZIP layout compatible with installed clients.

## Scope and verification

- Run `dotnet build MyIsland.sln` (and `dotnet build src/MyIsland/MyIsland.csproj -c Release -warnaserror`) as well as the relevant regression checks in `tests/MyIsland.*Tests/`.
- Windows features must leave a freshly published `dist/MyIsland.exe` for the user to try (`dotnet publish src/MyIsland/MyIsland.csproj -p:PublishProfile=win-x64`), launched interactively through Explorer (`explorer.exe dist\MyIsland.exe`).
- For UI changes, run `MyIsland.exe --snapshot <dir>`, verify `snapshot.txt` ends in `done`, run `node scripts/check-snapshots.mjs <dir>`, and inspect the generated PNGs.
- Keep personal account details and signing credentials out of public issues, documentation, logs, and source. Describe signing requirements generically; configure the actual identity privately.
