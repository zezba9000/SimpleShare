# SimpleShare

SimpleShare is a peer-to-peer file-sharing desktop app for Windows, macOS, and Linux, built with C#, Avalonia UI, and .NET 10.

## Share files

1. Open the current SimpleShare build on both devices.
2. Select the other device under **Nearby devices**, or enter its address under **Connect by IP**. The receiving device displays its address and listening port under **This device**.
3. Accept the connection request on the receiving device. That connection lets both users browse each other’s drives and copy files in either direction until disconnect. Auto-accept is off by default.
4. Both panes open at their device’s drive list. Each heading names the computer. Click **Open** beside a drive or folder. The address bar shows the full folder path in that computer’s native format. Copy it, or paste another folder path and press **Enter** or **Go**. Clear the bar and press **Enter** to return to the drive list.
5. To download, select files or folders on the right and click **← Copy to this PC**. They go into the folder open on the left. If the left pane still shows the drive list, choose a destination when prompted. To upload, open the destination folder on the right, select local items on the left and click **Copy to remote PC →**. Copies preserve empty folders and leave existing destination files intact.

Discovery uses UDP port `45830`. File transfers use TCP port `45831` by default. For incoming internet connections, enable **Allow internet connections through my router** in Settings to request UPnP or NAT-PMP forwarding and see the external address. Transfers use unencrypted TCP.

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
