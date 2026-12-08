# SimpleShare

SimpleShare is a peer-to-peer file-sharing desktop app for Windows, macOS, and Linux, built with C#, Avalonia UI, and .NET 10.

## Share files

1. Open SimpleShare on both devices. In **Settings**, choose the folder to share. The default is the `SimpleShare` folder in your home directory.
2. Select the other device under **Nearby devices**, or enter its address under **Connect by IP**. The receiving device displays its address and listening port under **This device**.
3. Accept the connection request on the receiving device. Auto-accept is off by default.
4. The left pane lists this device’s drives. Click **Open** beside a drive or folder, or use **Browse…** to jump to a local folder. The right pane starts in the peer’s shared folder. To browse the peer’s drives, click **↑ Up** at the top of that shared folder. Both devices need a build with drive browsing. The peer can grant access for this connection, including when connection requests are auto-accepted.
5. Open the destination folder, select files or folders in the source pane, then choose **Send selected** or **Receive selected**. Copies preserve empty folders and leave existing destination files intact.

Discovery uses UDP port `45830`. File transfers use TCP port `45831` by default. For incoming internet connections, enable **Allow internet connections through my router** in Settings to request UPnP or NAT-PMP forwarding and see the external address. Transfers use unencrypted TCP.

## Run from source

Install the .NET 10 SDK or a newer SDK that can target `net10.0`. Start the app from the repository root.

```sh
dotnet run --project SimpleShare/SimpleShare.csproj
```

Run the loopback file-transfer tests with `dotnet test SimpleShare.slnx`.

## Publish a self-contained release

Both scripts publish the desktop app in Release configuration and include the .NET runtime. Pass a runtime identifier to build one target, or omit it to build all six.

| Platform | x64 | ARM64 |
| --- | --- | --- |
| Windows | `win-x64` | `win-arm64` |
| macOS | `osx-x64` (Intel) | `osx-arm64` (Apple silicon) |
| Linux | `linux-x64` | `linux-arm64` |

**Windows** (Command Prompt or PowerShell)

```bat
.\publish.bat win-x64
```

**macOS or Linux** (example for Apple silicon)

```sh
sh ./publish.sh osx-arm64
```

Distribute the entire `artifacts/publish/<runtime-id>/` directory. Launch `SimpleShare.exe` on Windows or run `./SimpleShare` on macOS and Linux. If copying the directory from Windows drops the executable permission, run `chmod +x SimpleShare` in the destination directory first.
