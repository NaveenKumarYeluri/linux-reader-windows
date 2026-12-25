# AGENTS.md — Linux File Reader for Windows

Compact orientation guide for AI coding agents. Keep changes minimal, strictly read-only, and verified with Release build + tests.

## Toolchain & Commands

- **Target Framework**: `.NET 11` (`net11.0` for Core/CLI/Tests, `net11.0-windows` for WPF GUI).
- **Runtime vs Build Philosophy**:
  - End-user / dev machines install the **.NET 11 runtime** to *run* apps, not a global SDK.
  - **GitHub Actions** (`ci.yml` / `release.yml`, `dotnet-version: '11.0.x'`) is the primary build, test, and release pipeline.
  - For local builds/tests without a system SDK, download a portable **.NET 11 SDK** into `%TEMP%\dotnet11`:
    ```powershell
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile "$env:TEMP\dotnet-install.ps1" -UseBasicParsing
    & "$env:TEMP\dotnet-install.ps1" -Channel 11.0 -InstallDir "$env:TEMP\dotnet11" -NoPath
    ```
  - Then invoke `& "$env:TEMP\dotnet11\dotnet.exe"` instead of `dotnet` on `PATH` (which on the host may only contain runtimes).
- **Build**: `dotnet build LinuxReader.sln --configuration Release`
- **Test**: `dotnet test LinuxReader.sln --configuration Release --no-build --verbosity normal`
- **Publish GUI (portable single-file)**:
  `dotnet publish src/LinuxReader.Gui/LinuxReader.Gui.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true`
- **Publish CLI (portable single-file)**:
  `dotnet publish src/LinuxReader.Cli/LinuxReader.Cli.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true`

## Architecture Map

- `src/LinuxReader.Core/` (`net11.0`) — Pure filesystem & I/O engine (zero WPF dependency):
  - `IO/`: `SafeDiskStream` (strict `GENERIC_READ` + sector-aligned buffering), `SubStream`, `DeviceManager`, `PhysicalDriveInfo`
  - `Partitions/`: `GptReader`, `MbrReader`, `PartitionInfo`, `PartitionScanner`, `FilesystemSignatureDetector` (LUKS v1/v2, Btrfs, XFS, NTFS, exFAT, FAT)
  - `Ext4/`: `Ext4Superblock`, `Ext4BlockGroupDescriptor`, `Ext4BlockReader` (extents + direct/single/double/triple indirect), `Ext4FileStream` (binary extent lookup), `Ext4DirectoryReader`, `Ext4FileSystem` (`ListDirectory`, `Search`, cancellable `ExtractFile`/`ExtractDirectory`/`ExtractTransferPlan`/`ExtractTransferPlanToZip`), `Ext4Item` (`Ext4ItemSorter`, `NormalizeLinuxPath`), `Ext4TransferManifest` (`Ext4TransferPlan`, `GetTopLevelRelativePaths`, sanitization/dedup), `FileHashUtility` (streaming SHA-256 & MD5)
  - `Settings/`: `UserBookmarksStore` (JSON recent images & pinned Linux paths)
  - `Versioning/`: `AppUpdateChecker` (SemVer parser, GitHub Release JSON parser, `https://github.com` URL sanitizer, async update check)
  - `SampleImageGenerator.cs` — Synthetic GPT/Ext4 image builder used by CLI & tests
- `src/LinuxReader.Cli/` (`net11.0`) — `Program.cs` (`linux-reader-cli`: `list-drives`, `list-partitions`, `info`, `ls`, `cat`, `hash`, `extract`, `create-sample`; supports `--json`)
- `src/LinuxReader.Gui/` (`net11.0-windows`, WPF):
  - `MainWindow.xaml(.cs)` — Drive/partition picker, directory tree, breadcrumb + `Ctrl+L` path bar, bookmarks/recent images (`BtnTogglePin`, `BtnBookmarks`), debounced/recursive search (`ChkSearchSubfolders`), sortable `LstFiles`, preview pane (text/hex/image + `BtnComputeHash`), drag-and-drop (`DragDrop/VirtualFileDataObject.cs`, `PartitionSession.cs`), `Ctrl+C` clipboard staging (works in Admin mode where UAC/UIPI blocks drag-and-drop), async folder/ZIP export (`PbExport`, `BtnCancelExport`, `CtxExportZip`), `Ctrl+0` / `BtnResetWindow`, `BtnVersionInfo` badge
  - `AboutWindow.xaml(.cs)` — Version, distribution mode (`Portable Single-File` vs `Installed`), privilege level, runtime info, window size, GitHub Release update checker
  - `WindowStateManager.cs` — Per-monitor DPI window bounds & pane width persistence (`%LOCALAPPDATA%\LinuxReader\window-state.json`), `GetAppVersionDisplay()`, `GetDistributionInfo()`
- `tests/LinuxReader.Tests/` (`net11.0`, xUnit) — `BookmarksTests`, `Ext4Tests`, `FeatureTests`, `FilesystemSignatureTests`, `PartitionTests`, `SafeDiskStreamTests`, `SecurityTests`, `SubStreamTests`, `TransferManifestTests`, `UpdateCheckerTests`

## Key Invariants & Gotchas

1. **Read-Only Safety**: Never open drives/images with write flags or modify filesystem metadata.
2. **Test Project TFM**: `LinuxReader.Tests` targets `net11.0` (not `net11.0-windows`) and cannot reference `LinuxReader.Gui`. Put pure, unit-testable logic in `LinuxReader.Core`.
3. **UIA Testing on Portable EXE**: Single-file self-contained `LinuxReader.exe` takes >1s to extract/start; poll `$proc.Refresh()` until `$proc.MainWindowHandle -ne [IntPtr]::Zero` before creating `AutomationElement.FromHandle`.
4. **Key UI Automation IDs**: `ChkSearchSubfolders`, `BtnTogglePin`, `BtnBookmarks`, `BtnEditPath`, `BtnComputeHash`, `TxtDetailHashes`, `BtnResetWindow`, `BtnVersionInfo`, `ColHdrName`, `ColHdrSize`, `ColHdrPermissions`, `ColHdrModified`, `ColHdrType`, `PbExport`, `BtnCancelExport`, `CtxExportZip`.
5. **Release Version Bump Locations** (keep all in sync before tagging `vX.Y.Z`):
   - `src/LinuxReader.Core/LinuxReader.Core.csproj`
   - `src/LinuxReader.Cli/LinuxReader.Cli.csproj`
   - `src/LinuxReader.Gui/LinuxReader.Gui.csproj`
   - `installer/Install.ps1` (`DisplayVersion`)
   - `installer/setup.iss` (`MyAppVersion`)
   - Design-time XAML defaults: `src/LinuxReader.Gui/MainWindow.xaml` (`BtnVersionInfo`), `src/LinuxReader.Gui/AboutWindow.xaml` (`TxtAboutSubtitle`, `TxtValVersion`)
6. **CI & Releases**:
   - `.github/workflows/ci.yml` — builds, tests, and publishes on `main`/`master` push & PR.
   - `.github/workflows/release.yml` — triggers on pushing tag `v*`; packages both `SelfContained-NoDotNet` and `RequiresDotNet11` GUI/CLI zips and Inno Setup installers, generates `SHA256SUMS.txt`, publishes GitHub Release.
7. **.NET 11 WPF Single-File Gotcha**: Keep `<IncludeAllContentForSelfExtract>true</IncludeAllContentForSelfExtract>` in `LinuxReader.Gui.csproj`; without it, `.NET 11` throws `BadImageFormatException` loading mixed-mode `DirectWriteForwarder.dll` on startup.
8. **Security Invariants**:
   - Validate untrusted header offsets/sizes with overflow-safe bounds checks (`count > buffer.Length - offset`, `logBlockSize <= 6`, `partitionEntrySize <= 4096`, `MaxExtentDepth = 5`, cycle-checked `visitedBlocks`, `MaxDirectoryBytes = 64 MiB`).
   - Enforce canonical root-containment (`EnsurePathInsideRoot` / `ValidateAndNormalizeZipPath`) on folder and ZIP extraction.
   - Warn (default **No**) before launching executable/script extensions via `OpenWithDefaultApp`; stage previews under random GUID subfolders.
   - Never pass user/install paths to `cmd.exe /c`; use `Remove-Item -LiteralPath` with safe quoting in `installer/Uninstall.ps1`.
