# Windows Toolkit — Design by Andiez

The unified Windows maintenance application is in [WindowsToolkit](./WindowsToolkit/).

- WPF / C# / .NET 8
- Windows 10 / 11, x64
- Self-contained single-file EXE is built by GitHub Actions.
- Legacy BAT files remain in the repository for reference and rollback; they have not been deleted or silently modified.

See [build instructions and feature notes](./WindowsToolkit/README.md).

**Protected rule:** Print Spooler (`Spooler`) must never be disabled, set to Manual, stopped, or changed in the Registry.
