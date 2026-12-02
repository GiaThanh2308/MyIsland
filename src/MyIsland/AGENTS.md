# Windows agent instructions

Read [ARCHITECTURE.md](../../ARCHITECTURE.md) and [the Windows development guide](../../docs/windows/development.md). Commands below run from the repository root. These rules also apply to the Windows test projects and packaging changes.

## After every Windows feature

Rebuild the executable so it can be tried immediately:

```powershell
dotnet publish src/MyIsland/MyIsland.csproj -p:PublishProfile=win-x64
```

This writes `dist\MyIsland.exe`. If a normal MyIsland instance locks it, you may stop that process, publish, and restart it without asking. For parallel test instances, use unique `MYISLAND_INSTANCE` and `MYISLAND_DATA_DIR` values and only stop processes you started, by PID.

Always start the interactive app through Explorer, never directly:

```powershell
explorer.exe dist\MyIsland.exe
```

One exception: a test instance for the debug channel (`--debug-control`) may be launched directly when it has its own `--data-dir` and a unique `MYISLAND_INSTANCE`, because its data never mixes with the user's. Such a run never opens the welcome tour by itself; end it with `MyIsland.exe debug quit` (or stop it by PID), and never drive the user's own instance. See [Debug channel](../../docs/windows/development.md#debug-channel).

Packaged agent hosts can give directly launched children a private `%LOCALAPPDATA%` under `%LOCALAPPDATA%\Packages\...\LocalCache\Local\MyIsland`. Settings saved there are invisible to the app the user launches, and the reverse also applies. Reading `%LOCALAPPDATA%\MyIsland` from an agent shell may likewise inspect the private copy. Use an explicit test data directory when inspecting or verifying settings.

Snapshot and CLI tests are noninteractive exceptions: run `--snapshot` with isolated data, inspect the generated PNGs for UI changes, and check `snapshot.txt` ends in `done`.

Keep both publish profiles' intermediate/output paths separate. Keep `MyIsland.exe` and `MyIsland-self-contained.zip` layout consistent across publish profiles.
