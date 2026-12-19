# SimpleShare

SimpleShare is a peer-to-peer file-sharing desktop app for Windows, macOS, and Linux, built with C#, Avalonia UI, and .NET 10.

## Share files

1. Open the same SimpleShare version on both devices (check the title bar). Connections are blocked if the versions differ or either device is too old to report its version.
2. Select the other device under **Nearby devices**, or enter its address under **Connect by IP**. The receiving device displays its address and listening port under **This device**.
3. Accept the connection request on the receiving device. Both users can then browse the locations the other shares and copy files in either direction. Auto-accept is off by default.
4. The left pane opens at your drive list. The right pane opens at the peer’s drive list or shared Home. Click **Open** beside a folder, or paste a path in the address bar and press **Enter**. Drive paths use the device’s native format; paths inside Home look like `~/Photos/2026`. Clear the address and press **Enter** to return to the top level.
5. To download, select files or folders on the right and click **← Copy to this PC**. They go into the folder open on the left. If the left pane still shows the drive list, choose a destination when prompted. To upload, open the destination folder on the right, select local items on the left and click **Copy to remote PC →**. Copies preserve empty folders and leave existing destination files intact.

In either pane, open a drive or folder and choose **New Folder…** (Ctrl+Shift+N) to enter a folder name. To move files or folders, select them, choose **Cut**, open another folder in the same pane and choose **Paste**. Use Ctrl+X and Ctrl+V when the file list has focus. On macOS use Command instead of Ctrl. Each pane keeps its own pending cut. Originals stay in place until you paste. Moves stop at the first error and never overwrite an existing item. Folders must stay on the same filesystem. Disconnecting clears pending cuts.

Select one file or folder in either pane and choose **Rename…** or press F2. The dialog selects the name before the file extension. Renaming never overwrites another item.

**Delete…** (or the Delete key) asks for confirmation and permanently removes selected items on that pane’s device, including folder contents. There is no undo. If a deletion fails partway through, some contents may already be gone.

Under **Settings → Remote access to this device**, **Full Access** (the default) exposes drives accessible to your account. Choose **Share Folders** and use **Add folder…** or **Remove selected** to limit what peers can browse, copy, move and delete. Auto-accepted connections have these same permissions. An empty list shares nothing. Switching modes retains your list. The setting applies whether you initiate or accept the connection and does not limit your own local pane.

Connection requests, paths, and file contents use TLS with AES-GCM over TCP (`45831` by default). Both devices need an updated build; there is no plaintext fallback. Encryption protects against passive interception but does not verify the other device’s identity. Local discovery still announces device names and ports over unencrypted UDP (`45830`). For incoming internet connections, enable **Allow internet connections through my router** in Settings to request UPnP or NAT-PMP forwarding and see the external address.

If discovery works in only one direction, check the inbound UDP rule for the executable you actually launched and its active network profile. Windows firewall application rules are tied to the executable’s path. Use **Connect by IP** with the address shown on the other computer to connect directly.

## Run from source

Install the .NET 10 SDK or a newer SDK that can target `net10.0`. Check out [SimpleUpdate](https://github.com/zezba9000/SimpleUpdate) beside this repository, so `../SimpleUpdate/SimpleUpdate/SimpleUpdate.csproj` exists. The app references the updater core and links its Avalonia update button. Start the app from the SimpleShare repository root.

```sh
dotnet run --project SimpleShare/SimpleShare.csproj
```

Run the loopback file-transfer tests with `dotnet test SimpleShare.slnx`.

## Publish a self-contained release

Both scripts publish the desktop app in Release configuration with a trimmed .NET runtime and no debug symbol files. Pass a runtime identifier to build one target, or omit it to build all seven.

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

To publish an updatable GitHub release, install Python 3 and sign in to the GitHub CLI (`gh`). From the repository root run `.\publish_to_github.bat 1.2.3` on Windows or `sh ./publish_to_github.sh 1.2.3` on macOS/Linux. For local archives without a GitHub login or upload, append `--package-only`, for example `sh ./publish_to_github.sh 1.2.3 --package-only`. Both forms set the version metadata in your checkout.

## Updating SimpleShare

Extract the release archive for your OS and architecture into its own writable folder and keep the files together. A source build or raw publish folder can check for updates, but installing requires the `simpleupdate.files.json` manifest from a release package. SimpleShare quietly checks its GitHub releases on startup. If a newer build is available, **Check for updates** at the top of the window changes to **Update available…**. Click the button at any time for a result, including when you’re offline.

Restarting closes the current sharing session and interrupts file transfers. Finish copying files first, or choose **Not now** to stay connected. Only **Install and restart** starts the download; leave SimpleShare running and the updater will relaunch it. Reconnect to your peer when you’re ready.
