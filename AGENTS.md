# AGENTS.md

## Project Overview

**SimpleShare** is a cross-platform (Windows, macOS, Linux) peer-to-peer file sharing application built with C# and Avalonia UI.

It streams files over AES-GCM encrypted TLS connections on TCP. Local network discovery is performed via periodic UDP broadcasts. Internet connections to known remote IP addresses are supported by automatically opening router ports using existing `NATUtils` methods.

### Core User Flow

1. Application launches as a normal window, centered on the primary screen.
2. On startup the app begins broadcasting its presence every few seconds and starts a TCP listener (host) that remains open for the lifetime of the process.
3. A list of discovered local devices is shown. Users can also manually connect to a known remote IP.
4. Connecting to a peer sends a connection request. The remote user must accept it, unless the “auto-accept connection requests” setting is enabled.
5. Once a session is established, the UI shows a dual-pane file browser:
   - **Left pane**: local filesystem
   - **Right pane**: remote filesystem
6. Users can select multiple files and/or folders and copy them in either direction.
7. Each file is transferred independently as a raw stream over the existing TCP connection. Folder structure is preserved by sending relative path information before the file data.

## Tech Stack

- **.NET 10** (target framework `net10.0`)
- **Avalonia UI** (cross-platform desktop, standard code-behind style)
- **System.Net.Sockets** for TCP client/server and UDP/TCP broadcast discovery
- Custom `NATUtils` for UPnP / NAT-PMP port mapping
- Target frameworks: `net10.0` with Avalonia desktop targets for win, osx, linux

## Architecture Guidelines

- Standard Avalonia desktop app with code-behind (no MVVM).
  - `.axaml` files define layout.
  - `.axaml.cs` code-behind handles UI events, state, and coordination.
  - Services contain networking, file I/O, discovery, and NAT logic.
- Prefer dependency injection or simple constructor injection for services if useful; direct instantiation is fine for a focused app.
- Keep all networking fully asynchronous (`async`/`await`, `CancellationToken`).
- Never block the UI thread with network or disk I/O.

### Suggested Project Structure

```
SimpleShare/
├── SimpleShare.sln
├── src/
│   └── SimpleShare/
│       ├── App.axaml
│       ├── App.axaml.cs
│       ├── Program.cs
│       ├── Views/
│       │   ├── MainWindow.axaml
│       │   ├── MainWindow.axaml.cs
│       │   ├── DualPaneView.axaml          # connected session UI
│       │   ├── DualPaneView.axaml.cs
│       │   ├── SettingsView.axaml
│       │   └── SettingsView.axaml.cs
│       ├── Models/
│       │   ├── DeviceInfo.cs
│       │   ├── TransferItem.cs
│       │   └── ConnectionRequest.cs
│       ├── Services/
│       │   ├── DiscoveryService.cs         # periodic broadcast + listener
│       │   ├── HostService.cs              # always-on TCP listener
│       │   ├── ConnectionService.cs        # connect / accept handshake
│       │   ├── FileTransferService.cs      # raw file streaming
│       │   ├── FileSystemService.cs        # local + remote listing/navigation
│       │   └── NatService.cs               # wraps NATUtils
│       └── Utils/
│           └── NATUtils.cs                 # existing methods
└── tests/
    └── SimpleShare.Tests/
```

## UI Requirements

- Main window must start **centered** on the screen:
  ```xml
  WindowStartupLocation="CenterScreen"
  ```
  (or equivalent in code-behind / `WindowStartupLocation.CenterScreen`).
- Before a connection: show device list + connect button + settings.
- After a successful connection: switch to (or show) the dual-pane file browser.
- Left pane = local files, right pane = remote files.
- Each device independently grants Full Access (default, drive list and native paths) or Share Folders (virtual Home with `~/` paths, only the configured folders). The local pane remains unrestricted. Both directions use the same accepted connection; resolve all incoming operations against the local session’s export map, never the remote peer’s advertised mode.
- Support multi-select of files and folders.
- Provide clear visual feedback for transfers (progress, status, errors).

## Networking & Protocol Notes

- **Discovery**: Broadcast presence (device name, IP, listening port) every few seconds via UDP (or TCP) broadcast. Listen for broadcasts from other SimpleShare instances.
- **Host**: Always keep a `TcpListener` open while the application is running.
- **Connection handshake**:
  1. Client connects to the host’s TCP port and negotiates TLS with AES-GCM. Never fall back to plaintext.
  2. Client sends its app release (`MAJOR.MINOR.PATCH`) in the connection request. The host rejects a missing or different release before approval, including auto-accept.
  3. Host shows an accept/reject prompt (or auto-accepts if the setting is enabled).
  4. On accept, the host includes its own release. The client must verify an exact match before entering the dual-pane session.
- **File transfer**:
  - Send each file separately over the same TCP stream.
  - Recommended simple framing (implement something robust):
    - Message type (enum / byte)
    - Relative path (string)
    - File length (long)
    - Raw file bytes
  - Folders: either recurse and send contained files with relative paths, or implement a dedicated “start folder” / “end folder” message.
- **Internet mode**: When connecting to a known remote IP, use `NATUtils` to request port forwarding on the local router before (or while) listening.

## Coding Standards

- Use **C# 12+** features where they improve clarity.
- Prefer `async`/`await` everywhere for I/O.
- Handle cross-platform path differences (`Path.Combine`, `Path.DirectorySeparatorChar`, etc.).
- Dispose sockets, streams, and `CancellationTokenSource`s properly (`IAsyncDisposable` where appropriate).
- Log important events (discovery, connect, transfer start/end, errors) — even a simple console or file logger is fine early on.
- Do **not** assume Windows-specific APIs (avoid `System.Windows`, WPF, WinForms, etc.).
- Do **not** introduce MVVM frameworks or patterns unless explicitly requested.

## Testing & Development Commands

```bash
# Restore & build
dotnet restore
dotnet build

# Run (from project directory)
dotnet run --project SimpleShare

# Run tests
dotnet test
```

- Prefer writing unit tests for pure services (file path handling, message framing, etc.).
- Exercise the handshake and raw file transfers with loopback sockets.

The solution includes a package-free loopback suite run by `dotnet test`. Inside TLS the wire protocol uses a length-prefixed JSON header followed by raw bytes for each file. Received files are staged beside their destination and committed without overwriting existing files. Discovery broadcasts on active IPv4 subnets and responds directly to announcements on UDP 45830. The listener prefers TCP 45831. Settings can enable router mapping for incoming internet requests. Connecting to a public IPv4 address also requests a mapping for that session.

## Security & Safety Notes

- Peer encryption does not authenticate device identities. Treat all remote input as untrusted.
- Sanitize and validate remote paths before writing files (prevent path traversal).
- Consider adding optional simple authentication or a shared secret in a later iteration.
- Auto-accept is a convenience setting — make it clearly visible and off by default.
- Never hard-code credentials or sensitive data.

## Agent Instructions

- When implementing new features, keep the dual-pane experience and always-on host behavior intact.
- Prefer small, focused changes. Ask before introducing new NuGet packages.
- Preserve cross-platform compatibility at all times.
- When touching networking code, ensure cancellation and proper cleanup on disconnect.
- Update this file if major architectural decisions change.

---

*This file is intended for AI coding agents (Cursor, Claude Code, Codex, Copilot, etc.). Keep it concise and actionable.*
