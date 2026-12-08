using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using SimpleShare.Services;

var root = Directory.CreateTempSubdirectory("SimpleShare-tests-");
try
{
    var left = new SharedFolder(root.CreateSubdirectory("left").FullName);
    var right = new SharedFolder(root.CreateSubdirectory("right").FullName);
    foreach (var path in new[] { "../other", "/tmp", "C:/root", "dir/../x", "a\\b", "CON.txt", "a.", "a//b" })
        await MustFail(() => Task.Run(() => left.CreateFolder(path)), typeof(InvalidDataException));
    Check(!new ShareSettings().AutoAccept, "Requests require approval by default.");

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
    bool allowDrives = false;
    int drivePrompts = 0;
    await using var host = new HostService((_, _, _) => Task.FromResult(allow ? right : null),
        async peer => { await incoming.Writer.WriteAsync(peer); await peer.Completion; }, 0,
        (_, _) => { drivePrompts++; return Task.FromResult(allowDrives); });
    await using var client = new HostService((_, _, _) => Task.FromResult<SharedFolder?>(null),
        async peer => { await outgoing.Writer.WriteAsync(peer); await peer.Completion; }, 0);
    var endpoint = new IPEndPoint(IPAddress.Loopback, host.Port);

    await MustFail(() => client.ConnectAsync(endpoint, left, token), typeof(IOException), "declined");
    allow = true;
    var connected = client.ConnectAsync(endpoint, left, token);
    var a = await outgoing.Reader.ReadAsync(token);
    var b = await incoming.Reader.ReadAsync(token);
    async Task CheckListing() =>
        Check((await a.ListRemoteAsync("").WaitAsync(token)).Any(f => f.Name == "notes.bin"), "Remote listing");
    await CheckListing();

    var leftSelection = left.List("", token);
    var rightSelection = right.List("", token);
    await Task.WhenAll(a.CopyAsync(true, "", "", leftSelection),
        b.CopyAsync(true, "", "", rightSelection)).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(right.Root, "photos", "image.bin")).SequenceEqual(payload), "Sent bytes");
    Check(File.ReadAllBytes(Path.Combine(left.Root, "notes.bin")).SequenceEqual(other), "Simultaneous upload");
    Check(Directory.Exists(Path.Combine(right.Root, "photos", "empty")), "Empty subfolder");
    Check(new FileInfo(Path.Combine(right.Root, "empty.txt")).Length == 0, "Zero-byte file");

    await MustFail(() => a.CopyAsync(true, "", "", [new("empty.txt", false, 0)]), typeof(IOException), "Already exists");
    await CheckListing();
    left.CreateFolder("received");
    right.CreateFolder("received");
    await Task.WhenAll(
        a.CopyAsync(false, "", "received", [new("photos", true, 0), new("notes.bin", false, 0)]),
        b.CopyAsync(false, "", "received", [new("notes.bin", false, 0)])).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(left.Root, "received", "photos", "image.bin")).SequenceEqual(payload), "Downloaded folder");
    Check(File.ReadAllBytes(Path.Combine(right.Root, "received", "notes.bin")).SequenceEqual(other), "Simultaneous download");
    await MustFail(() => a.ListRemoteAsync("../other"), typeof(IOException));
    await CheckListing();

    var browsed = new SharedFolder(root.CreateSubdirectory("local browser").FullName);
    browsed.CreateFolder("work");
    await File.WriteAllBytesAsync(Path.Combine(browsed.Root, "work", "draft.bin"), payload);
    await a.CopyAsync(true, "", "received", browsed.List("", token), browsed.Root).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(right.Root, "received", "work", "draft.bin")).SequenceEqual(payload), "Send from browsed folder");
    await a.CopyAsync(false, "received", "", [new("notes.bin", false, 0)], browsed.Root).WaitAsync(token);
    Check(File.ReadAllBytes(Path.Combine(browsed.Root, "notes.bin")).SequenceEqual(other), "Receive into browsed folder");
    Check(!(await b.ListRemoteAsync("").WaitAsync(token)).Any(f => f.Name == "work"), "Browsing preserves peer's shared root");

    var drive = OperatingSystem.IsWindows() ? root.FullName[..1] : "Filesystem";
    var drivePath = SharedFolder.Child(DriveLocations.Root, drive);
    var nativeRoot = Path.GetPathRoot(root.FullName)!;
    var outsideShare = drivePath + "/" + Path.GetRelativePath(nativeRoot, browsed.Root).Replace(Path.DirectorySeparatorChar, '/');
    Check(a.PeerSupportsDrives, "Remote advertises drive browsing");
    await MustFail(() => a.ListRemoteAsync(outsideShare), typeof(IOException), "approval");
    await MustFail(() => a.CopyAsync(true, "", outsideShare, [new("empty.txt", false, 0)]), typeof(IOException), "approval");
    await MustFail(() => a.ListRemoteAsync(DriveLocations.Root), typeof(IOException), "allow");
    allowDrives = true;
    var drives = await a.ListRemoteAsync(DriveLocations.Root);
    Check(drives.Any(f => f.IsDrive && f.IsFolder && f.Name == drive), "Approved drive listing");
    Check((await a.ListRemoteAsync(outsideShare)).Any(f => f.Name == "work"), "Navigate beyond the shared folder");
    await a.CopyAsync(true, "", outsideShare, [new("empty.txt", false, 0)]);
    Check(File.Exists(Path.Combine(browsed.Root, "empty.txt")), "Send to selected remote drive folder");
    await a.CopyAsync(false, outsideShare + "/work", "", [new("draft.bin", false, 0)]);
    Check(File.ReadAllBytes(Path.Combine(left.Root, "draft.bin")).SequenceEqual(payload), "Receive from selected remote drive folder");
    await MustFail(() => a.ListRemoteAsync(drivePath + "/../outside"), typeof(IOException));
    await a.ListRemoteAsync(DriveLocations.Root);
    Check(drivePrompts == 2, "Drive access granted once for this session");

    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    b.Progress += p => { if (!p.Sending && p.Path == "interrupted.bin") started.TrySetResult(); };
    using (var file = File.Create(Path.Combine(left.Root, "interrupted.bin"))) file.SetLength(64L * 1024 * 1024);
    var partial = a.CopyAsync(true, "", "", [new("interrupted.bin", false, 0)]);
    await started.Task.WaitAsync(token);
    await b.DisposeAsync();
    await MustFail(() => partial, typeof(Exception));
    await connected.WaitAsync(token);
    Check(!File.Exists(Path.Combine(right.Root, "interrupted.bin")) &&
        !Directory.EnumerateFiles(right.Root, ".simpleshare-part-*").Any(), "Partial transfer cleanup");

    var again = client.ConnectAsync(endpoint, left, token);
    var reconnected = await outgoing.Reader.ReadAsync(token);
    await MustFail(() => reconnected.ListRemoteAsync(outsideShare), typeof(IOException), "approval");
    await reconnected.DisposeAsync();
    await again.WaitAsync(token);
    Console.WriteLine("Passed path validation, handshake, simultaneous transfers, collision recovery, interrupted writes, and reconnect.");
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
