using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using SimpleShare.Services;

var root = Directory.CreateTempSubdirectory("SimpleShare-tests-");
try
{
    var left = new SharedFolder(root.CreateSubdirectory("left").FullName);
    var right = new SharedFolder(root.CreateSubdirectory("right").FullName);
    FileEntry[] listing = [new("Photos", true, 0), new("my-photo.JPG", false, 12), new("notes.txt", false, 5)];
    Check(FileEntry.Filter(listing, " PHOTO ").SequenceEqual(listing[..2]), "Search matches files and folders in listing order");
    Check(FileEntry.Filter(listing, ".jpg").Single() == listing[1], "Search by extension ignores case");
    Check(FileEntry.Filter(listing, "missing").Length == 0 && FileEntry.Filter(listing, "").Length == 3,
        "Clearing a search restores the entire listing");
    var local = new SharedFolder(root.CreateSubdirectory("local operations").FullName);
    local.CreateNewFolder("", "New folder");
    local.CreateNewFolder("", "destination");
    await MustFail(() => Task.Run(() => local.CreateNewFolder("", "New folder")), typeof(IOException), "Already exists");
    await MustFail(() => Task.Run(() => local.CreateNewFolder("", "../outside")), typeof(InvalidDataException));
    await File.WriteAllTextAsync(Path.Combine(local.Root, "example.txt"), "local");
    local.Rename("example.txt", false, "renamed.txt");
    local.Rename("New folder", true, "renamed folder");
    Check(File.ReadAllText(Path.Combine(local.Root, "renamed.txt")) == "local" &&
        Directory.Exists(Path.Combine(local.Root, "renamed folder")), "Local file and folder rename");
    await MustFail(() => Task.Run(() => local.Rename("renamed.txt", false, "../outside")), typeof(InvalidDataException));
    local.Rename("renamed.txt", false, "example.txt");
    local.Rename("renamed folder", true, "New folder");
    local.MoveTo("example.txt", false, new SharedFolder(Path.Combine(local.Root, "New folder")));
    local.MoveTo("New folder", true, new SharedFolder(Path.Combine(local.Root, "destination")));
    Check(File.Exists(Path.Combine(local.Root, "destination", "New folder", "example.txt")), "Local file and folder moves");
    local.Delete("destination", true, CancellationToken.None);
    Check(local.List("", CancellationToken.None).Length == 0, "Local recursive deletion");
    foreach (var path in new[] { "../other", "/tmp", "C:/root", "dir/../x", "a\\b", "CON.txt", "a.", "a//b" })
        await MustFail(() => Task.Run(() => left.CreateFolder(path)), typeof(InvalidDataException));
    Check(!new ShareSettings().AutoAccept, "Requests require approval by default.");
    var legacy = JsonSerializer.Deserialize<ShareSettings>("""{"AutoAccept":true,"InternetMode":true}""")!;
    Check(legacy.AutoAccept && legacy.InternetMode && !legacy.SharedFoldersOnly && legacy.SharedFolders.Length == 0,
        "Existing settings retain full access and connection preferences.");

    left.CreateFolder("photos/empty");
    var payload = RandomNumberGenerator.GetBytes(4 * 1024 * 1024 + 17);
    await File.WriteAllBytesAsync(Path.Combine(left.Root, "photos", "image.bin"), payload);
    await File.WriteAllBytesAsync(Path.Combine(left.Root, "empty.txt"), []);
    var other = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 9);
    await File.WriteAllBytesAsync(Path.Combine(right.Root, "notes.bin"), other);

    var outgoing = Channel.CreateUnbounded<PeerSession>();
    var incoming = Channel.CreateUnbounded<PeerSession>();
    bool allow = false;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var token = deadline.Token;
    int hostPrompts = 0;
    var hostSettings = new ShareSettings();
    var clientSettings = new ShareSettings();
    await using var host = new HostService((_, _, _) => { hostPrompts++; return Task.FromResult(allow); },
        async peer => { await incoming.Writer.WriteAsync(peer); await peer.Completion; }, 0, () => hostSettings);
    await using var client = new HostService((_, _, _) => throw new Exception("Unexpected reverse connection"),
        async peer => { await outgoing.Writer.WriteAsync(peer); await peer.Completion; }, 0, () => clientSettings);
    var endpoint = new IPEndPoint(IPAddress.Loopback, host.Port);

    await MustFail(() => client.ConnectAsync(endpoint, token), typeof(IOException), "declined");
    allow = true;
    var connected = client.ConnectAsync(endpoint, token);
    var a = await outgoing.Reader.ReadAsync(token);
    var b = await incoming.Reader.ReadAsync(token);
    string NativeAddress(string path) => OperatingSystem.IsMacOS() && path.StartsWith("/var/") ? "/private" + path : path;
    string DevicePath(string path) => DriveLocations.FromAddress(NativeAddress(path), OperatingSystem.IsWindows());
    Check(FileLocations.FromHomeAddress("~/") == FileLocations.Home &&
        FileLocations.FromHomeAddress("~/My Files/Docs") == FileLocations.Home + "/My Files/Docs", "Shared Home addresses");
    await MustFail(() => Task.FromResult(FileLocations.FromHomeAddress(left.Root)), typeof(IOException));
    var linked = Path.Combine(root.FullName, "linked");
    try { Directory.CreateSymbolicLink(linked, left.Root); }
    catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { /* Requires developer mode or elevation. */ }
    catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314) { }
    if (Directory.Exists(linked))
    {
        var linkedRoots = FileLocations.FromSharedFolders([NativeAddress(Path.Combine(linked, "photos"))]);
        await MustFail(() => Task.FromResult(linkedRoots.Resolve(FileLocations.Home + "/photos")), typeof(IOException), "Linked");
    }
    string rightPath = DevicePath(right.Root), leftPath = DevicePath(left.Root);
    var deviceListings = await Task.WhenAll(a.ListRemoteAsync(DriveLocations.Root), b.ListRemoteAsync(DriveLocations.Root)).WaitAsync(token);
    Check(deviceListings.All(entries => entries.Length > 0 && entries.All(f => f.IsDrive)), "Both device roots list drives");
    Check(hostPrompts == 2, "One declined request and one accepted request");
    Check(DriveLocations.FromAddress(@"d:\My Files\docs\..\", true) == ":drives/D/My Files", "Windows address");
    Check(DriveLocations.FromAddress("/home/a b/", false) == ":drives/Filesystem/home/a b", "Unix address");
    async Task CheckListing() =>
        Check((await a.ListRemoteAsync(rightPath).WaitAsync(token)).Any(f => f.Name == "notes.bin"), "Remote listing");
    await CheckListing();

    var leftSelection = left.List("", token);
    var rightSelection = right.List("", token);
    await Task.WhenAll(a.CopyAsync(true, left.Root, rightPath, leftSelection),
        b.CopyAsync(true, right.Root, leftPath, rightSelection)).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(right.Root, "photos", "image.bin")).SequenceEqual(payload), "Sent bytes");
    Check(File.ReadAllBytes(Path.Combine(left.Root, "notes.bin")).SequenceEqual(other), "Simultaneous upload");
    Check(Directory.Exists(Path.Combine(right.Root, "photos", "empty")), "Empty subfolder");
    var scratch = root.CreateSubdirectory("left/scratch");
    var scratchFile = new FileEntry("move.txt", false, 0);
    await File.WriteAllTextAsync(Path.Combine(left.Root, scratchFile.Name), "move me", token);
    await b.MoveRemoteAsync(leftPath, scratchFile, leftPath + "/scratch");
    Check(File.ReadAllText(Path.Combine(scratch.FullName, scratchFile.Name)) == "move me" &&
        !File.Exists(Path.Combine(left.Root, scratchFile.Name)), "Reverse-direction remote move on a drive");
    await b.DeleteRemoteAsync(leftPath + "/scratch", scratchFile);
    Check(!scratch.EnumerateFileSystemInfos().Any(), "Remote file deletion");
    await b.DeleteRemoteAsync(leftPath, new("scratch", true, 0));
    await MustFail(() => b.DeleteRemoteAsync(DriveLocations.Root, deviceListings[1][0]), typeof(IOException));
    Check(new FileInfo(Path.Combine(right.Root, "empty.txt")).Length == 0, "Zero-byte file");

    await MustFail(() => a.CopyAsync(true, left.Root, rightPath, [new("empty.txt", false, 0)]), typeof(IOException), "Already exists");
    await CheckListing();
    left.CreateFolder("received");
    right.CreateFolder("received");
    await Task.WhenAll(
        a.CopyAsync(false, Path.Combine(left.Root, "received"), rightPath, [new("photos", true, 0), new("notes.bin", false, 0)]),
        b.CopyAsync(false, Path.Combine(right.Root, "received"), leftPath, [new("notes.bin", false, 0)])).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(left.Root, "received", "photos", "image.bin")).SequenceEqual(payload), "Downloaded folder");
    Check(File.ReadAllBytes(Path.Combine(right.Root, "received", "notes.bin")).SequenceEqual(other), "Simultaneous download");
    await MustFail(() => a.ListRemoteAsync("../other"), typeof(IOException));
    await CheckListing();

    var browsed = new SharedFolder(root.CreateSubdirectory("local browser").FullName);
    browsed.CreateFolder("work");
    await File.WriteAllBytesAsync(Path.Combine(browsed.Root, "work", "draft.bin"), payload);
    await a.CopyAsync(true, browsed.Root, rightPath + "/received", browsed.List("", token)).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(right.Root, "received", "work", "draft.bin")).SequenceEqual(payload), "Send from browsed folder");
    await a.CopyAsync(false, browsed.Root, rightPath + "/received", [new("notes.bin", false, 0)]).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(browsed.Root, "notes.bin")).SequenceEqual(other), "Receive into browsed folder");
    await MustFail(() => a.ListRemoteAsync(rightPath + "/../outside"), typeof(IOException));
    Check(hostPrompts == 2, "Bidirectional browsing and transfers use the single accepted connection");

    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    b.Progress += p => { if (!p.Sending && p.Path.EndsWith("/interrupted.bin")) started.TrySetResult(); };
    using (var file = File.Create(Path.Combine(left.Root, "interrupted.bin"))) file.SetLength(64L * 1024 * 1024);
    var partial = a.CopyAsync(true, left.Root, rightPath, [new("interrupted.bin", false, 0)]);
    await started.Task.WaitAsync(token);
    await b.DisposeAsync();
    await MustFail(() => partial, typeof(Exception));
    await connected.WaitAsync(token);
    Check(!File.Exists(Path.Combine(right.Root, "interrupted.bin")) &&
        !Directory.EnumerateFiles(right.Root, ".simpleshare-part-*").Any(), "Partial transfer cleanup");

    var duplicate = root.CreateSubdirectory("second/right");
    hostSettings = new() { SharedFoldersOnly = true, SharedFolders = [NativeAddress(right.Root), NativeAddress(duplicate.FullName)] };
    var saved = JsonSerializer.Deserialize<ShareSettings>(JsonSerializer.Serialize(hostSettings))!;
    Check(saved.SharedFoldersOnly && saved.SharedFolders.SequenceEqual(hostSettings.SharedFolders), "Folder settings round trip");
    var again = client.ConnectAsync(endpoint, token);
    var reconnected = await outgoing.Reader.ReadAsync(token);
    var reverse = await incoming.Reader.ReadAsync(token);
    Check(reconnected.RemoteRoot == FileLocations.Home && reverse.RemoteRoot == DriveLocations.Root, "Peers choose modes independently");
    var shares = await reconnected.ListRemoteAsync(reconnected.RemoteRoot);
    Check(shares.Select(e => e.Name).SequenceEqual(["right", "right (2)"]) && shares.All(e => e.IsFolder && !e.IsDrive),
        "Home shows only named shared folders and disambiguates matching names");
    var firstShare = FileLocations.FromHomeAddress("~/right");
    var secondShare = FileLocations.FromHomeAddress("~/right (2)");
    Check((await reconnected.ListRemoteAsync(firstShare)).Any(f => f.Name == "notes.bin"), "Open first shared folder");
    await reconnected.CopyAsync(true, left.Root, secondShare, [new("empty.txt", false, 0), new("photos", true, 0)]).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(duplicate.FullName, "photos", "image.bin")).SequenceEqual(payload), "Upload into second share");
    var download = root.CreateSubdirectory("download");
    await reconnected.CopyAsync(false, download.FullName, FileLocations.Home, [new("right (2)", true, 0)]).WaitAsync(token);
    Check(File.Exists(Path.Combine(download.FullName, "right (2)", "empty.txt")), "Download a whole share from Home");
    await MustFail(() => reconnected.ListRemoteAsync(DriveLocations.Root), typeof(IOException));
    await MustFail(() => reconnected.ListRemoteAsync(leftPath), typeof(IOException));
    await MustFail(() => reconnected.ListRemoteAsync(firstShare + "/../left"), typeof(IOException));
    await MustFail(() => reconnected.CopyAsync(false, download.FullName, leftPath, [new("notes.bin", false, 0)]), typeof(IOException));
    await File.WriteAllTextAsync(Path.Combine(left.Root, "unshared-destination.txt"), "not exported");
    await MustFail(() => reconnected.CopyAsync(true, left.Root, rightPath, [new("unshared-destination.txt", false, 0)]), typeof(IOException));
    await MustFail(() => reconnected.CopyAsync(true, left.Root, FileLocations.Home, [new("photos", true, 0)]), typeof(IOException));
    Check(!File.Exists(Path.Combine(right.Root, "unshared-destination.txt")) && (await reconnected.ListRemoteAsync(secondShare)).Length == 2,
        "Declined writes leave disk and session intact");
    var photos = new FileEntry("photos", true, 0);
    var emptyFile = new FileEntry("empty.txt", false, 0);
    await MustFail(() => reconnected.DeleteRemoteAsync(FileLocations.Home, shares[0]), typeof(IOException));
    await MustFail(() => reconnected.MoveRemoteAsync(FileLocations.Home, shares[0], secondShare), typeof(IOException));
    await MustFail(() => reconnected.DeleteRemoteAsync(leftPath, photos), typeof(IOException));
    await MustFail(() => reconnected.DeleteRemoteAsync(firstShare + "/../left", photos), typeof(IOException));
    await MustFail(() => reconnected.DeleteRemoteAsync(secondShare, photos with { IsFolder = false }), typeof(IOException));
    await MustFail(() => reconnected.MoveRemoteAsync(secondShare, photos, leftPath), typeof(IOException));
    await MustFail(() => reconnected.MoveRemoteAsync(secondShare, photos, firstShare + "/../left"), typeof(IOException));
    await MustFail(() => reconnected.MoveRemoteAsync(secondShare, photos, secondShare + "/photos"), typeof(IOException));
    await MustFail(() => reconnected.MoveRemoteAsync(secondShare, photos, firstShare), typeof(IOException), "already exists");
    await MustFail(() => reconnected.MoveRemoteAsync(secondShare, emptyFile, firstShare), typeof(IOException), "already exists");
    await MustFail(() => reconnected.RenameRemoteAsync(FileLocations.Home, shares[0], "other"), typeof(IOException));
    await MustFail(() => reconnected.RenameRemoteAsync(leftPath, photos, "other"), typeof(IOException));
    await MustFail(() => reconnected.RenameRemoteAsync(firstShare, emptyFile, "notes.bin"), typeof(IOException));
    await MustFail(() => reconnected.RenameRemoteAsync(firstShare, photos, "received"), typeof(IOException));
    await reconnected.RenameRemoteAsync(secondShare, photos, "Album");
    var album = secondShare + "/Album";
    await reconnected.RenameRemoteAsync(album, new("image.bin", false, 0), "new image.bin");
    Check(File.ReadAllBytes(Path.Combine(duplicate.FullName, "Album", "new image.bin")).SequenceEqual(payload) &&
        !Directory.Exists(Path.Combine(duplicate.FullName, "photos")), "Remote rename preserves nested content");
    await reconnected.RenameRemoteAsync(album, new("new image.bin", false, 0), "image.bin");
    await reconnected.RenameRemoteAsync(secondShare, photos with { Name = "Album" }, "photos");
    await MustFail(() => reconnected.CreateRemoteFolderAsync(FileLocations.Home, "forbidden"), typeof(IOException));
    await MustFail(() => reconnected.CreateRemoteFolderAsync(leftPath, "forbidden"), typeof(IOException));
    await MustFail(() => reconnected.CreateRemoteFolderAsync(firstShare, "../outside"), typeof(InvalidDataException));
    await reconnected.CreateRemoteFolderAsync(firstShare, "destination");
    await MustFail(() => reconnected.CreateRemoteFolderAsync(firstShare, "destination"), typeof(IOException), "Already exists");
    await MustFail(() => reconnected.CreateRemoteFolderAsync(firstShare, "empty.txt"), typeof(IOException), "Already exists");
    await reconnected.CreateRemoteFolderAsync(firstShare + "/destination", "New subfolder");
    Check((await reconnected.ListRemoteAsync(firstShare + "/destination")).Single().Name == "New subfolder",
        "Remote folder creation inside a shared folder");
    foreach (var entry in new[] { photos, emptyFile })
        await reconnected.MoveRemoteAsync(secondShare, entry, firstShare + "/destination");
    Check((await reconnected.ListRemoteAsync(secondShare)).Length == 0 &&
        File.ReadAllBytes(Path.Combine(right.Root, "destination", "photos", "image.bin")).SequenceEqual(payload) &&
        Directory.Exists(Path.Combine(right.Root, "destination", "photos", "empty")), "Move across exports preserves folder contents");
    await reconnected.DeleteRemoteAsync(firstShare, new("destination", true, 0));
    Check(!Directory.Exists(Path.Combine(right.Root, "destination")) &&
        (await reconnected.ListRemoteAsync(firstShare)).Any(e => e.Name == "photos"), "Recursive deletion leaves siblings and session intact");
    await reconnected.DisposeAsync();
    await again.WaitAsync(token);

    clientSettings = hostSettings with { SharedFolders = [] };
    hostSettings = saved with { SharedFolders = [NativeAddress(right.Root), NativeAddress(Path.Combine(right.Root, "photos", "empty"))] };
    var third = client.ConnectAsync(endpoint, token);
    var reduced = await outgoing.Reader.ReadAsync(token);
    var empty = await incoming.Reader.ReadAsync(token);
    Check((await reduced.ListRemoteAsync(reduced.RemoteRoot)).Length == 2, "Updated shares appear on reconnect");
    await MustFail(() => reduced.DeleteRemoteAsync(firstShare, photos), typeof(IOException), "shared folder root");
    await MustFail(() => reduced.MoveRemoteAsync(firstShare + "/photos", new("empty", true, 0), firstShare),
        typeof(IOException), "shared folder root");
    await MustFail(() => reduced.RenameRemoteAsync(firstShare, photos, "album"), typeof(IOException), "shared folder root");
    Check(Directory.Exists(Path.Combine(right.Root, "photos", "empty")), "Overlapping exports protect nested roots");
    if (Directory.Exists(linked))
    {
        Directory.CreateSymbolicLink(Path.Combine(right.Root, "shortcut"), left.Root);
        await MustFail(() => reduced.DeleteRemoteAsync(firstShare + "/shortcut", emptyFile), typeof(IOException), "Linked");
        await MustFail(() => reduced.MoveRemoteAsync(firstShare, emptyFile, firstShare + "/shortcut"), typeof(IOException), "Linked");
        Check(File.Exists(Path.Combine(left.Root, "empty.txt")), "Linked destinations remain untouched");
    }
    await MustFail(() => reduced.ListRemoteAsync(secondShare), typeof(IOException));
    Check(empty.RemoteRoot == FileLocations.Home && (await empty.ListRemoteAsync(empty.RemoteRoot)).Length == 0,
        "An outgoing connection can expose an empty Home");
    await MustFail(() => empty.ListRemoteAsync(leftPath), typeof(IOException));
    await reduced.DisposeAsync();
    await third.WaitAsync(token);
    // Only the simulated peer can announce to the service; it must learn the host from a direct reply.
    var discovered = new TaskCompletionSource<DeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
    var myId = Guid.NewGuid();
    await using var discovery = new DiscoveryService(myId, host.Port, d => discovered.TrySetResult(d), Console.WriteLine, new(IPAddress.Loopback, 0));
    using var oneWay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var peerId = Guid.NewGuid();
    var announcement = JsonSerializer.SerializeToUtf8Bytes(new { Protocol = "SimpleShare/2", Id = peerId, Name = "Peer", Port = client.Port });
    await oneWay.SendAsync(announcement, new IPEndPoint(IPAddress.Loopback, discovery.Port), token);
    var response = await oneWay.ReceiveAsync(token);
    using var reply = JsonDocument.Parse(response.Buffer);
    Check((await discovered.Task.WaitAsync(token)).Id == peerId && reply.RootElement.GetProperty("IsReply").GetBoolean()
        && reply.RootElement.GetProperty("Id").GetGuid() == myId && reply.RootElement.GetProperty("Port").GetInt32() == host.Port,
        "One-way announcement discovers both endpoints");
    await TransportTests.RunAsync();
    Console.WriteLine("Passed two-way browsing, access modes, transfers, path validation, reconnect and asymmetric discovery.");
}
finally { root.Delete(true); }

static void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException($"Failed: {description}");
}

static async Task MustFail(Func<Task> action, Type type, string? contains = null)
{
    try { await action(); }
    catch (Exception ex) when (type.IsInstanceOfType(ex) &&
        (contains == null || ex.Message.Contains(contains, StringComparison.OrdinalIgnoreCase))) { return; }
    throw new InvalidOperationException($"Expected {type.Name}.");
}
