# Windows Toolkit

**Design by Andiez** — Windows 10/11 maintenance and diagnostics app built with C# / WPF / .NET 8.

## Build locally
1. Install Visual Studio 2022 with the **.NET desktop development** workload, or install the .NET 8 SDK on Windows.
2. Open `WindowsToolkit.csproj`.
3. Choose Release and build. The app requests Administrator permission because selected tools manage Windows services and system settings.

## Features in this initial app version
- RAM snapshot and top memory-consuming processes.
- Optional service profile, read-only inspection, one-time service baseline backup and restore.
- TEMP, DirectX/NVIDIA shader (including a dedicated GPU cache action), Discord, Chrome and Edge cache cleanup.
- Game Mode, HAGS and Hibernate/Fast Startup preferences with Registry exports before changes.
- Steam Store DNS / ping / TCP 443 diagnostics.
- DISM RestoreHealth + SFC Scannow with progress and results shown in the app (no log files).
- CPU/process and driver scan results shown in the app without automatically creating report files.
- Startup Apps and Visual Effects shortcuts.

## Protected components
Print Spooler (`Spooler`) is explicitly protected: never disabled, set to Manual, stopped, or edited in Registry. Windows Update, Defender, audio, networking, RPC, Pagefile, NVIDIA and Xbox services are not part of the optional service profile.

## Data and restore
Only recovery data is stored under `%ProgramData%\WindowsToolkit` (service baseline, Registry/DNS backups, and the required SMART utility). The app does not write startup, operation, or updater log files. Diagnostic reports are displayed in the app instead of being saved automatically. The service baseline is saved once and is not overwritten by later runs. Registry exports are snapshots; importing an entire snapshot later may overwrite subsequent changes in that registry branch.

## Build artifact
GitHub Actions builds a self-contained Windows x64 single-file executable and publishes it as a workflow artifact. The source repository does not contain a prebuilt EXE until the workflow has run successfully.
