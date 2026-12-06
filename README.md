# Lumen

[简体中文](README.zh-CN.md) · [Downloads](https://github.com/katzzy/Lumen/releases) · [MIT License](LICENSE)

Lumen is a native Windows x64 serial and SSH terminal built with C#, .NET 10, and WPF. Each tab has its own connection, terminal history, and session settings. Terminal emulation uses the bundled libghostty-vt Windows x64 DLL.

## Install

Download the installer or a ZIP from [GitHub Releases](https://github.com/katzzy/Lumen/releases). Run the `setup.exe` download to install Lumen for your Windows account. For either ZIP, extract it and run `Lumen.exe`.

| Package | Runtime | Session profiles |
| --- | --- | --- |
| `portable` | Included | `data/sessions.json` next to the executable. Extract to a writable directory. |
| `setup` | Included | `%LOCALAPPDATA%/Lumen2/sessions.json` |
| `light` | Requires .NET 10 Desktop Runtime (x64) | `%LOCALAPPDATA%/Lumen2/sessions.json` |

For Windows version requirements, see [Microsoft's .NET support matrix](https://learn.microsoft.com/dotnet/core/install/windows#supported-versions).

## Quick start

1. Click **+** or press **Ctrl+T** to open a serial or SSH session. Choose **Save for later** to reuse it from **Saved sessions**. The Lumen icon returns to the start screen, where you can reopen recent saved sessions directly.
2. For serial, choose a COM port and baud rate. Expand **Advanced serial settings** to change framing, flow control, DTR/RTS, encoding, newline, and reconnect behavior before opening.
3. For SSH, enter the host, port, and username. You can also choose **Open SSH in terminal** from **Session commands** and enter `ssh user@host` or `ssh -p 10022 user@host`. Compare the displayed SHA-256 host key fingerprint with the server's fingerprint before accepting it. Known host keys are stored in `ssh-hosts.json` next to the session profiles. Save a profile to reuse the endpoint and username. Enter the password at each connection.
4. Select **Try the memory demo** on the start screen to try the terminal with an in-memory loopback.

| Shortcut | Action |
| --- | --- |
| Ctrl+Tab / Ctrl+W | Switch sessions / close the current tab |
| Ctrl+F | Find text or hexadecimal bytes in terminal output |
| Ctrl+Shift+C / Ctrl+Shift+V | Copy / paste |
| Shift+Page Up / Shift+Page Down | Scroll terminal history |

## Terminal features

Once an SSH session is connected, click the folder icon in the title bar or choose **Remote files (SFTP)** from **Session commands**. Browse local and remote folders side by side. Select a file and click **Upload** or **Download** to transfer it to the other pane's current folder. The remote pane also supports creating folders, renaming items, and deleting files or empty folders. The browser closes when its SSH session disconnects. One login supplies both SSH and SFTP authentication.

- **Serial and VT terminal** supports UTF-8 and GB18030, VT cursor controls, colors, and alternate screens. The session menu includes live baud-rate changes, DTR/RTS controls, DSR monitoring, and a 250 ms Break.
- **Hex view** displays the most recent buffered raw bytes, up to 96 KiB. **Send hex bytes in terminal** accepts sequences such as `00 FF 1A 0D`.
- **Automation** includes quick commands, line highlighting, paced paste, raw and UTF-8 receive logs, and scripts with `send`, `hex`, `wait`, and `expect`.
- **File transfer** over serial supports XMODEM CRC, XMODEM-1K CRC, XMODEM-Checksum, and single-file YMODEM. Start the matching transfer on the peer before choosing **Send file** or **Receive file**.
- **Saved sessions** supports JSON import and export. An imported profile replaces an existing profile with the same name.

### Session operations

Open **Session commands** with the sliders icon in the title bar. Type to filter by command or group, use the arrow keys to select a result, and press Enter to run it or Esc to close the panel.

- Open **Session settings** from the tab's context menu to edit a disconnected session. **Disconnect** stops the connection and automatic retries. Automatic reconnect uses delays of 1, 2, 4, 8, 15, and 30 seconds, resetting after 10 seconds online.
- **Lock session** blocks sending and starting new transfers. Search and copy remain available. Use the transfer progress bar to cancel a transfer.
- Quick commands use `name | command`. Highlight rules use `#RRGGBB | regex` and use the first matching rule for each row. Highlight expressions use .NET's non-backtracking regex engine.
- Session settings let you add a delay and wait for a specific echo after each pasted line. Each echo wait is limited to five seconds. A text receive log decodes bytes using the session encoding and appends UTF-8 text with control sequences preserved. A raw log appends the original bytes. Disconnecting closes the log.
- Script commands take one instruction per line. `send` adds the configured newline, `hex` sends bytes, `wait` takes milliseconds, and `expect` waits up to five seconds for a literal string after the previous send or match. Lines beginning with `#` are comments.

```text
send help
expect ready
wait 100
hex 00 FF 0D
```

Profile saves merge changes already written by other Lumen instances. If profiles fail to load, back up and repair the file shown in the error, then choose **Saved sessions → Reload saved sessions**.

A changed SSH host key blocks the connection. After verifying that the server intentionally changed its key, use **Forget saved SSH host key** in the session menu before reconnecting. The remote PTY follows the terminal dimensions when the window is resized.

Received files are written to a temporary file in the destination directory and moved into place after a successful transfer. Lumen asks before replacing an existing file. XMODEM keeps the contents of the last block by default. Enable the option to strip trailing `0x1A` only when those bytes are padding.

## Build and test

Use Windows x64, the .NET 10 SDK, and PowerShell 7.2 or later. Run these commands from the repository root.

```powershell
dotnet build Lumen.slnx -c Release
dotnet run --project src/Lumen/Lumen.csproj -c Release
dotnet run --project tests/Lumen.Tests/Lumen.Tests.csproj -c Release
```

Run `./build.ps1` to build, run the test harness, and create both ZIP variants, `SHA256SUMS.txt`, and `packages.json` in `artifacts/release`. Use `-Offline` when dependencies and runtime packs are already cached. Pass `-Installer` to also create the per-user Windows installer with Inno Setup 6.3 or newer. Pass `-InnoCompiler` if `ISCC.exe` is in a custom location. Run `./scripts/verify.ps1` to smoke-test and benchmark the packaged app. Pass `-BaselineZip` to compare with an older build.

## Source layout

| Path | Responsibility |
| --- | --- |
| `src/Lumen` | WPF application. `MainWindow.*.cs` covers tabs, menus, profiles, search, and rendering updates. `TerminalView.cs` draws terminal output. `Theme/` holds shared styles and vector graphics. |
| `src/Lumen.Core` | Transport interfaces, session lifecycle, terminal emulation, profile storage, and XMODEM/YMODEM. Start with `Session.cs`, `Terminal.cs`, and `GhosttyTerminal.cs`. |
| `src/Lumen.Serial` | Windows COM enumeration, configuration, and asynchronous I/O. |
| `src/Lumen.Ssh` | SSH.NET transport, remote PTY sizing, and host key verification. |
| `tests/Lumen.Tests` | Console-based regression harness for the terminal, connections, profiles, and file transfers. |
| `tests/Lumen.Bench` | Benchmark harness used by the package verification script. |

The bundled libghostty-vt release and license are recorded in `third-party/ghostty-vt`. Both transports implement `IConnection`. A `Session` owns the connection lifecycle and routes incoming bytes to the terminal or an active file transfer. The WPF terminal view draws from row snapshots, reusing unchanged rows between frames.

For bug reports or pull requests, include steps to reproduce the behavior and the relevant test or verification results.

## License

Lumen is available under the [MIT License](LICENSE). Dependency notices are included in the `notices/` folder in release packages.
