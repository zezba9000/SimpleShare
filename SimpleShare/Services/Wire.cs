using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleShare.Services;

// Each control frame is a big-endian 32-bit length and a UTF-8 JSON header.
// Put and File frames are followed immediately by exactly Length raw bytes.
internal sealed record Frame(string Type, string Path = "", long Length = 0, string Text = "",
    FileEntry[]? Entries = null, Guid Instance = default, bool DeviceBrowsing = false, bool SharedFoldersOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppVersion = null);

internal static class Wire
{
    public const string Hello = "SimpleShare/2";
    private const int MaxHeader = 4 * 1024 * 1024;

    public static async Task<Frame> ReadAsync(Stream stream, CancellationToken token, int limit = MaxHeader)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length <= 0 || length > limit) throw new InvalidDataException("Invalid message size.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token);
        var frame = JsonSerializer.Deserialize<Frame>(data);
        if (frame?.Type is null || frame.Path is null || frame.Text is null || frame.Length < 0 ||
            frame.Path.Length > 4096 || frame.Text.Length > 2048 ||
            (frame.Length != 0 && frame.Type is not ("Put" or "File")))
            throw new InvalidDataException("Invalid message header.");
        return frame;
    }

    public static async Task WriteAsync(Stream stream, Frame frame, CancellationToken token)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (data.Length > MaxHeader) throw new InvalidDataException("Folder listing is too large to send.");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(data, token);
    }

    public static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128 &&
        !System.Linq.Enumerable.Any(name, char.IsControl);
}
