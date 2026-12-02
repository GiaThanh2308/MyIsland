# Releases

MyIsland is a Windows-only repository.

## Windows packaging

- Stable tags are `vX.Y.Z`, such as `v0.4.1`.
- Every Windows release includes `MyIsland.exe` and `MyIsland-self-contained.zip`.
- The ZIP contains one root entry, `MyIsland.exe`. No parent folder, README, signature sidecar, or additional file belongs inside it.
- Both executables are Windows x64, carry the version, and retain their runtime variant. Publish profiles keep their ReadyToRun, intermediate, and bundle output directories separate.

## Publishing Windows

Local build and packaging checks:

- Build Windows without warnings (`dotnet build src/MyIsland/MyIsland.csproj -c Release -warnaserror`) and run phone-sharing, onboarding, and Windows behavior/CLI regressions.
- Publish both runtime variants and run `--verify-publish` to inspect both embedded runtime configurations and the ZIP's exact contents.
- Package MSIX locally with `pwsh src/MyIsland/Packaging/Build-Msix.ps1 -Version 0.9.0 -Register`. Remove it with `Get-AppxPackage MyIsland.App | Remove-AppxPackage`.
