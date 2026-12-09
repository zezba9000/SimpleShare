# SimpleShare

SimpleShare is a peer-to-peer file-sharing desktop app for Windows, macOS, and Linux, built with C#, Avalonia UI, and .NET 10.

## Share files

1. Open the current SimpleShare build on both devices.
2. Select the other device under **Nearby devices**, or enter its address under **Connect by IP**. The receiving device displays its address and listening port under **This device**.
3. Accept the connection request on the receiving device. Both users can then browse the locations the other shares and copy files in either direction. Auto-accept is off by default.
4. The left pane opens at your drive list. The right pane opens at the peer’s drive list or shared Home. Click **Open** beside a folder, or paste a path in the address bar and press **Enter**. Drive paths use the device’s native format; paths inside Home look like `~/Photos/2026`. Clear the address and press **Enter** to return to the top level.
5. To download, select files or folders on the right and click **← Copy to this PC**. They go into the folder open on the left. If the left pane still shows the drive list, choose a destination when prompted. To upload, open the destination folder on the right, select local items on the left and click **Copy to remote PC →**. Copies preserve empty folders and leave existing destination files intact.

Under **Settings → Remote access to this device**, **Full Access** (the default) exposes drives accessible to your account. Choose **Share Folders** and use **Add folder…** or **Remove selected** to set what peers can browse and write. An empty list shares nothing. Switching modes retains your list. The setting applies whether you initiate or accept the connection and does not limit your own local pane.

Connection requests, paths, and file contents use TLS with AES-GCM over TCP (`45831` by default). Both devices need an updated build; there is no plaintext fallback. Encryption protects against passive interception but does not verify the other device’s identity. Local discovery still announces device names and ports over unencrypted UDP (`45830`). For incoming internet connections, enable **Allow internet connections through my router** in Settings to request UPnP or NAT-PMP forwarding and see the external address.

If discovery works in only one direction, check the inbound UDP rule for the executable you actually launched and its active network profile. Windows firewall application rules are tied to the executable’s path. Use **Connect by IP** with the address shown on the other computer to connect directly.

## Run from source

Install the .NET 10 SDK or a newer SDK that can target `net10.0`. Start the app from the repository root.

```sh
dotnet run --project SimpleShare/SimpleShare.csproj
```

Run the loopback file-transfer tests with `dotnet test SimpleShare.slnx`.

## Publish a self-contained release

Both scripts publish the desktop app in Release configuration and include the .NET runtime. Pass a runtime identifier to build one target, or omit it to build all seven.

| Platform | x86 (32-bit) | x64 | ARM64 |
| --- | --- | --- | --- |
| Windows | `win-x86` | `win-x64` | `win-arm64` |
| macOS | — | `osx-x64` (Intel) | `osx-arm64` (Apple silicon) |
| Linux | — | `linux-x64` | `linux-arm64` |

Microsoft publishes the 32-bit x86 runtime for Windows only. [.NET 10 runtime downloads](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

**Windows** (Command Prompt or PowerShell)

```bat
.\publish.bat win-x86
```

**macOS or Linux** (example for Apple silicon)

```sh
sh ./publish.sh osx-arm64
```

Distribute the entire `artifacts/publish/<runtime-id>/` directory. Launch `SimpleShare.exe` on Windows or run `./SimpleShare` on macOS and Linux. If copying the directory from Windows drops the executable permission, run `chmod +x SimpleShare` in the destination directory first.
