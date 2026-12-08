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
    int hostPrompts = 0;
    await using var host = new HostService((_, _, _) => { hostPrompts++; return Task.FromResult(allow); },
        async peer => { await incoming.Writer.WriteAsync(peer); await peer.Completion; }, 0);
    await using var client = new HostService((_, _, _) => throw new Exception("Unexpected reverse connection"),
        async peer => { await outgoing.Writer.WriteAsync(peer); await peer.Completion; }, 0);
    var endpoint = new IPEndPoint(IPAddress.Loopback, host.Port);

    await MustFail(() => client.ConnectAsync(endpoint, token), typeof(IOException), "declined");
    allow = true;
    var connected = client.ConnectAsync(endpoint, token);
    var a = await outgoing.Reader.ReadAsync(token);
    var b = await incoming.Reader.ReadAsync(token);
    string NativeAddress(string path) => OperatingSystem.IsMacOS() && path.StartsWith("/var/") ? "/private" + path : path;
    string DevicePath(string path) => DriveLocations.FromAddress(NativeAddress(path), OperatingSystem.IsWindows());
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

    var again = client.ConnectAsync(endpoint, token);
    var reconnected = await outgoing.Reader.ReadAsync(token);
    await reconnected.ListRemoteAsync(DriveLocations.Root).WaitAsync(token);
    await reconnected.DisposeAsync();
    await again.WaitAsync(token);
    // Only the simulated peer can announce to the service; it must learn the host from a direct reply.
    var discovered = new TaskCompletionSource<DeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
    var myId = Guid.NewGuid();
    await using var discovery = new DiscoveryService(myId, host.Port, d => discovered.TrySetResult(d), Console.WriteLine, new(IPAddress.Loopback, 0));
    using var oneWay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var peerId = Guid.NewGuid();
    var announcement = JsonSerializer.SerializeToUtf8Bytes(new { Protocol = "SimpleShare/1", Id = peerId, Name = "Peer", Port = client.Port });
    await oneWay.SendAsync(announcement, new IPEndPoint(IPAddress.Loopback, discovery.Port), token);
    var response = await oneWay.ReceiveAsync(token);
    using var reply = JsonDocument.Parse(response.Buffer);
    Check((await discovered.Task.WaitAsync(token)).Id == peerId && reply.RootElement.GetProperty("IsReply").GetBoolean()
        && reply.RootElement.GetProperty("Id").GetGuid() == myId && reply.RootElement.GetProperty("Port").GetInt32() == host.Port,
        "One-way announcement discovers both endpoints");
    Console.WriteLine("Passed two-way browsing, native addresses, transfers, path validation, reconnect and asymmetric discovery.");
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
