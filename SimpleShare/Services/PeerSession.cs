using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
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
    private readonly SslStream stream;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly SemaphoreSlim writer = new(1);
    private readonly SemaphoreSlim requester = new(1);
    private readonly Channel<Frame> incoming = Channel.CreateBounded<Frame>(4);
    private Request? pending;
    private int disconnectRequested;
    private readonly Lazy<FileLocations> exports;
    public string PeerName { get; }
    public string RemoteRoot { get; }
    public Task<string> Completion { get; }
    internal CancellationToken SessionToken => token;
    public event Action<TransferProgress>? Progress;
    public event Action? FilesChanged;
    public event Action<string>? TransferFailed;

    internal PeerSession(TcpClient client, SslStream encryptedStream, string peerName, ShareSettings localSettings, bool remoteSharedFoldersOnly)
    {
        this.client = client;
        PeerName = peerName;
        stream = encryptedStream;
        RemoteRoot = remoteSharedFoldersOnly ? FileLocations.Home : DriveLocations.Root;
        exports = new(() => localSettings.SharedFoldersOnly
            ? FileLocations.FromSharedFolders(localSettings.SharedFolders) : DriveLocations.Discover());
        token = lifetime.Token;
        Completion = Task.Run(RunAsync);
    }

    public async Task<FileEntry[]> ListRemoteAsync(string path)
    {
        var reply = await RequestAsync(new("List", path), "Listing").ConfigureAwait(false);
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

    public Task CreateRemoteFolderAsync(string directory, string name)
    {
        SharedFolder.ValidateName(name);
        return RequestAsync(new("NewFolder", directory, Text: name), "Ok");
    }

    public Task RenameRemoteAsync(string directory, FileEntry entry, string newName)
    {
        SharedFolder.ValidateName(newName);
        return RequestAsync(new(entry.IsFolder ? "RenameFolder" : "RenameFile",
            SharedFolder.Child(directory, entry.Name), Text: newName), "Ok");
    }

    public Task DeleteRemoteAsync(string directory, FileEntry entry) =>
        RequestAsync(new(entry.IsFolder ? "DeleteFolder" : "DeleteFile", SharedFolder.Child(directory, entry.Name)), "Ok");

    public Task MoveRemoteAsync(string directory, FileEntry entry, string destination) =>
        RequestAsync(new(entry.IsFolder ? "MoveFolder" : "MoveFile", SharedFolder.Child(directory, entry.Name),
            Text: destination), "Ok");

    // Called on a worker because enumerating a folder and opening files can block.
    public Task CopyAsync(bool upload, string localDirectory, string remoteDirectory, IReadOnlyList<FileEntry> selection) =>
        Task.Run(async () =>
        {
            var local = new SharedFolder(localDirectory);
            foreach (var entry in selection)
                await CopyItemAsync(local, upload, upload ? "" : remoteDirectory, upload ? remoteDirectory : "", entry);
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
                case "Get": case "List": case "MakeFolder": case "NewFolder":
                case "DeleteFile": case "DeleteFolder": case "MoveFile": case "MoveFolder":
                case "RenameFile": case "RenameFolder":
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
                        if (request.Path == exports.Value.RootPath)
                        {
                            entries = exports.Value.List();
                        }
                        else
                        {
                            var (folder, path) = exports.Value.Resolve(request.Path);
                            entries = folder.List(path, token);
                        }
                        response = new("Listing", Entries: entries);
                        break;
                    case "Get":
                        var source = exports.Value.Resolve(request.Path);
                        file = source.Folder.OpenRead(source.RelativePath);
                        response = new("File", request.Path, file.Length);
                        break;
                    case "DeleteFile": case "DeleteFolder":
                        var item = exports.Value.ResolveSource(request.Path, request.Type == "DeleteFolder");
                        try { item.Folder.Delete(item.RelativePath, request.Type == "DeleteFolder", token); }
                        finally { FilesChanged?.Invoke(); }
                        response = new("Ok");
                        break;
                    case "RenameFile": case "RenameFolder":
                        var isFolder = request.Type == "RenameFolder";
                        var original = exports.Value.ResolveSource(request.Path, isFolder);
                        original.Folder.Rename(original.RelativePath, isFolder, request.Text);
                        FilesChanged?.Invoke();
                        response = new("Ok");
                        break;
                    case "MoveFile": case "MoveFolder":
                        exports.Value.Move(request.Path, request.Text, request.Type == "MoveFolder");
                        FilesChanged?.Invoke();
                        response = new("Ok");
                        break;
                    case "NewFolder":
                        var parent = exports.Value.Resolve(request.Path);
                        parent.Folder.CreateNewFolder(parent.RelativePath, request.Text);
                        FilesChanged?.Invoke();
                        response = new("Ok");
                        break;
                    case "MakeFolder":
                        var target = exports.Value.Resolve(request.Path);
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

    private async Task<Frame?> ReceiveFileAsync(SharedFolder? destination, string path, long length)
    {
        SharedFolder.IncomingFile? file = null;
        Frame? error = null;
        try
        {
            var (folder, relativePath) = destination == null ? exports.Value.Resolve(path) : (destination, path);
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
