using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SimpleShare.Services;

public sealed record TransferProgress(string Path, bool Sending, long Bytes, long Total);

public sealed class PeerSession : IAsyncDisposable
{
    private sealed record Request(string Expected, string? Destination, SharedFolder? DownloadFolder)
    {
        public TaskCompletionSource<Frame> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly TcpClient client;
    private readonly NetworkStream stream;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly SemaphoreSlim writer = new(1);
    private readonly SemaphoreSlim requester = new(1);
    private readonly Channel<Frame> incoming = Channel.CreateBounded<Frame>(4);
    private Request? pending;
    private int disconnectRequested;
    private readonly Func<string, CancellationToken, Task<bool>>? approveDrives;
    private volatile DriveLocations? sharedDrives;
    public bool PeerSupportsDrives { get; private set; }
    public string PeerName { get; }
    public SharedFolder Folder { get; }
    public Task<string> Completion { get; }
    public event Action<TransferProgress>? Progress;
    public event Action? FilesChanged;
    public event Action<string>? TransferFailed;

    public PeerSession(TcpClient client, string peerName, SharedFolder folder,
        Func<string, CancellationToken, Task<bool>>? approveDrives = null)
    {
        this.client = client;
        PeerName = peerName;
        Folder = folder;
        this.approveDrives = approveDrives;
        stream = client.GetStream();
        token = lifetime.Token;
        Completion = Task.Run(RunAsync);
    }

    public async Task<FileEntry[]> ListRemoteAsync(string path)
    {
        var reply = await RequestAsync(new("List", path), "Listing").ConfigureAwait(false);
        PeerSupportsDrives = reply.CanRequestDrives;
        if (reply.Entries is null || reply.Entries.Length > 8192)
            throw new InvalidDataException("Invalid remote folder listing.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in reply.Entries)
        {
            if (entry is null || entry.Size < 0 || !names.Add(entry.Name))
                throw new InvalidDataException("Invalid remote file entry.");
            SharedFolder.ValidateName(entry.Name);
        }
        return reply.Entries;
    }

    // Called on a worker because enumerating a folder and opening files can block.
    public Task CopyAsync(bool upload, string source, string destination, IReadOnlyList<FileEntry> selection, string? localRoot = null) =>
        Task.Run(async () =>
        {
            var local = localRoot == null ? Folder : new SharedFolder(localRoot);
            foreach (var entry in selection) await CopyItemAsync(local, upload, source, destination, entry);
        }, token);

    private async Task CopyItemAsync(SharedFolder local, bool upload, string source, string destination, FileEntry entry)
    {
        token.ThrowIfCancellationRequested();
        var from = SharedFolder.Child(source, entry.Name);
        var to = SharedFolder.Child(destination, entry.Name);
        if (from.Length > 4096 || to.Length > 4096) throw new IOException("Shared path is too long.");
        if (entry.IsFolder)
        {
            if (upload) await RequestAsync(new("MakeFolder", to), "Ok");
            else local.CreateFolder(to);
            var children = upload ? local.List(from, token) : await ListRemoteAsync(from);
            foreach (var child in children) await CopyItemAsync(local, upload, from, to, child);
        }
        else if (upload)
        {
            using var file = local.OpenRead(from);
            await RequestAsync(new("Put", to, file.Length), "Ok", file: file);
        }
        else await RequestAsync(new("Get", from), "File", to, downloadFolder: local);
    }

    private async Task<Frame> RequestAsync(Frame frame, string expected, string? destination = null, FileStream? file = null,
        SharedFolder? downloadFolder = null)
    {
        await requester.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var request = new Request(expected, destination, downloadFolder);
            Volatile.Write(ref pending, request);
            await SendAsync(frame, file).ConfigureAwait(false);
            var reply = await request.Reply.Task.WaitAsync(token).ConfigureAwait(false);
            if (reply.Type == "Error") throw new IOException(reply.Text);
            return reply;
        }
        finally
        {
            Volatile.Write(ref pending, null);
            requester.Release();
        }
    }

    private async Task<string> RunAsync()
    {
        Console.WriteLine($"Connected to {PeerName}.");
        var responder = RespondAsync();
        var reader = ReadAsync();
        var reason = "Disconnected.";
        try { await await Task.WhenAny(reader, responder); }
        catch (Exception) when (Volatile.Read(ref disconnectRequested) != 0) { reason = "Disconnected."; }
        catch (EndOfStreamException) { reason = "The peer disconnected."; }
        catch (Exception ex) { reason = ex.Message; }
        finally
        {
            lifetime.Cancel();
            client.Dispose();
            incoming.Writer.TryComplete();
            try { await Task.WhenAll(reader, responder); } catch (Exception) { /* Both loops are stopping. */ }
            lifetime.Dispose();
        }
        Console.WriteLine($"Disconnected from {PeerName}: {reason}");
        return reason;
    }

    private async Task ReadAsync()
    {
        while (true)
        {
            var frame = await Wire.ReadAsync(stream, token);
            switch (frame.Type)
            {
                case "Put":
                    var error = await ReceiveFileAsync(null, frame.Path, frame.Length);
                    frame = error ?? new Frame("Ok");
                    break;
                case "Get": case "List": case "MakeFolder":
                    break;
                case "Listing": case "File": case "Ok": case "Error":
                    var request = Volatile.Read(ref pending);
                    if (request is null || request.Reply.Task.IsCompleted ||
                        (frame.Type != "Error" && request.Expected != frame.Type))
                        throw new InvalidDataException("Unexpected peer response.");
                    if (frame.Type == "File")
                        frame = await ReceiveFileAsync(request.DownloadFolder!, request.Destination!, frame.Length) ?? frame;
                    request.Reply.SetResult(frame);
                    continue;
                default: throw new InvalidDataException("Unknown peer message.");
            }
            if (!incoming.Writer.TryWrite(frame)) throw new InvalidDataException("Too many pending peer requests.");
        }
    }

    private async Task RespondAsync()
    {
        await foreach (var request in incoming.Reader.ReadAllAsync(token))
        {
            FileStream? file = null;
            Frame response;
            try
            {
                switch (request.Type)
                {
                    case "List":
                        FileEntry[] entries;
                        if (request.Path == DriveLocations.Root)
                        {
                            if (sharedDrives == null)
                            {
                                if (approveDrives == null || !await approveDrives(PeerName, token))
                                    throw new UnauthorizedAccessException("The peer did not allow drive access.");
                                sharedDrives = DriveLocations.Discover();
                            }
                            entries = sharedDrives.List();
                        }
                        else
                        {
                            var (folder, path) = ResolvePeerPath(request.Path);
                            entries = folder.List(path, token);
                        }
                        response = new("Listing", Entries: entries, CanRequestDrives: approveDrives != null);
                        break;
                    case "Get":
                        var source = ResolvePeerPath(request.Path);
                        file = source.Folder.OpenRead(source.RelativePath);
                        response = new("File", request.Path, file.Length);
                        break;
                    case "MakeFolder":
                        var target = ResolvePeerPath(request.Path);
                        target.Folder.CreateFolder(target.RelativePath);
                        FilesChanged?.Invoke();
                        response = new("Ok");
                        break;
                    default: response = request; break; // The reader already consumed the Put body.
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { response = Failure(ex); }
            using (file) await SendAsync(response, file);
        }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException;

    private static Frame Failure(Exception ex)
    {
        Console.WriteLine($"File operation failed: {ex.Message}");
        return new("Error", Text: ex.Message[..Math.Min(ex.Message.Length, 1024)]);
    }

    private async Task SendAsync(Frame frame, FileStream? file)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Wire.WriteAsync(stream, frame, token).ConfigureAwait(false);
            if (file is not null && frame.Type is ("Put" or "File"))
                await StreamFileAsync(file, stream, frame.Path, frame.Length, true).ConfigureAwait(false);
        }
        catch
        {
            // A partial frame cannot be resumed on this stream.
            client.Dispose();
            throw;
        }
        finally { writer.Release(); }
    }

    private (SharedFolder Folder, string RelativePath) ResolvePeerPath(string path)
    {
        if (!DriveLocations.Contains(path)) return (Folder, path);
        var drives = sharedDrives ?? throw new UnauthorizedAccessException("Drive access requires approval on this device.");
        return drives.Resolve(path);
    }

    private async Task<Frame?> ReceiveFileAsync(SharedFolder? destination, string path, long length)
    {
        SharedFolder.IncomingFile? file = null;
        Frame? error = null;
        try
        {
            var (folder, relativePath) = destination == null ? ResolvePeerPath(path) : (destination, path);
            file = folder.CreateFile(relativePath);
        }
        catch (Exception ex) when (IsFileError(ex)) { error = Failure(ex); }
        using (file)
        {
            // Drain rejected bodies as well, so the next header stays aligned.
            var writeError = await StreamFileAsync(stream, file?.Stream ?? Stream.Null, path, length, false);
            if ((error ?? writeError) is { } failure)
            {
                TransferFailed?.Invoke(failure.Text);
                return failure;
            }
            try { file!.Commit(); }
            catch (Exception ex) when (IsFileError(ex))
            {
                TransferFailed?.Invoke(ex.Message);
                return Failure(ex);
            }
        }
        FilesChanged?.Invoke();
        return null;
    }

    private async Task<Frame?> StreamFileAsync(Stream input, Stream output, string path, long length, bool sending)
    {
        var buffer = new byte[65536];
        var timer = Stopwatch.StartNew();
        long done = 0;
        Frame? error = null;
        Console.WriteLine($"{(sending ? "Sending" : "Receiving")} {path} ({length} bytes)");
        Progress?.Invoke(new(path, sending, 0, length));
        while (done < length)
        {
            int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - done)), token);
            if (n == 0) throw new EndOfStreamException("File transfer was interrupted.");
            try { await output.WriteAsync(buffer.AsMemory(0, n), token); }
            catch (Exception ex) when (!sending && IsFileError(ex))
            {
                error = Failure(ex);
                output = Stream.Null;
            }
            done += n;
            if (timer.ElapsedMilliseconds >= 125 || done == length)
            {
                Progress?.Invoke(new(path, sending, done, length));
                timer.Restart();
            }
        }
        Console.WriteLine($"Finished streaming {path} ({done} bytes).");
        return error;
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref disconnectRequested, 1);
        client.Dispose();
        await Completion.ConfigureAwait(false);
    }
}
