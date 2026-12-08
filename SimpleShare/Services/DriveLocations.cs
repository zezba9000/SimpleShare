using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimpleShare.Services;

// Drive IDs on the wire are independent of the requesting OS.
public sealed class DriveLocations
{
    public const string Root = ":drives";
    private readonly Dictionary<string, string> roots;

    private DriveLocations(Dictionary<string, string> roots) => this.roots = roots;

    public static DriveLocations Discover()
    {
        var roots = OperatingSystem.IsWindows()
            ? Directory.GetLogicalDrives().ToDictionary(path => path[..1], path => path, StringComparer.Ordinal)
            : new Dictionary<string, string> { ["Filesystem"] = "/" };
        return new(roots);
    }

    public FileEntry[] List() => roots.Keys.Order().Select(name => new FileEntry(name, true, 0, true)).ToArray();

    public (SharedFolder Folder, string RelativePath) Resolve(string path)
    {
        if (!path.StartsWith(Root + "/", StringComparison.Ordinal)) throw new IOException("Open a drive first.");
        var parts = path[(Root.Length + 1)..].Split('/', 2);
        if (!roots.TryGetValue(parts[0], out var location)) throw new IOException("Drive is unavailable.");
        return (new SharedFolder(location), parts.Length == 2 ? parts[1] : "");
    }

    public static string Label(string drive) => drive == "Filesystem" ? "/" : drive + @":\";

    public static string FromAddress(string address, bool windows)
    {
        string drive;
        string tail;
        if (windows)
        {
            var text = address.Replace('\\', '/');
            if (text.Length < 2 || !char.IsAsciiLetter(text[0]) || text[1] != ':' || (text.Length > 2 && text[2] != '/'))
                throw new IOException(@"Enter a drive path on the remote device, such as C:\Users.");
            drive = char.ToUpperInvariant(text[0]).ToString();
            tail = text[2..];
        }
        else
        {
            if (!address.StartsWith('/')) throw new IOException("Enter an absolute path on the remote device, such as /home.");
            drive = "Filesystem";
            tail = address;
        }
        var parts = new List<string> { Root, drive };
        foreach (var part in tail.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 2) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            SharedFolder.ValidateName(part);
            parts.Add(part);
        }
        return string.Join('/', parts);
    }
}
