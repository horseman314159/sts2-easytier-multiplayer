# Build / 构建

Requirements: .NET 9 SDK (9.0.3xx as pinned in `global.json`), Godot 4.5.1 (Mono), and a locally installed, supported Slay the Spire 2 build. The game assemblies are **not** included in this repository. The build references your own installed `sts2.dll`, Harmony and Steamworks.NET.

## Linux / macOS shell

```sh
GODOT=godot ./scripts/build.sh "/path/to/Slay the Spire 2"
```

## Windows PowerShell

```powershell
./scripts/build.ps1 -GameRoot "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2" -Godot "C:\tools\Godot_v4.5.1-stable_mono_win64_console.exe"
```

Both scripts stage only the Mod's DLL, manifest (`sts2_lan_connect.json`) and generated PCK (`sts2_lan_connect.pck`) into `dist/sts2_lan_connect/` by default; they do not modify the game installation. The game’s assets and DLLs must not be redistributed. Starting with `0.2.0` (the pure managed C# transport line; see `docs/MANAGED-CANDIDATE.md`), EasyTier runs in-process without bundled native executables or a `peers.txt` file: always stage into a clean output directory and do **not** add legacy EasyTier binaries, platform directories, or test scripts to the Mod package.

Standalone source tests (no game process, no bundled EasyTier executables): `./scripts/test.sh` (plus `dotnet run --project tests/EasyTierLifecycleTests -c Release` for in-process managed transport/session lifecycle tests). To include supported game-assembly serialization tests, pass the installed `data_sts2_…` directory as the first argument, and optionally the staged Mod DLL as the second argument for the recovery, expanded lobby, Quick SL, combat log, and player-name bridge tests. For isolated loopback P2P/NAT fixture testing (`tests/ManagedNatFixture`), see `docs/MANAGED-CANDIDATE.md`; any external `easytier-core` binary used there is strictly a test-only relay harness and never part of the Mod build. Run the game separately with matching versions for live Steam, network and overlay checks.
