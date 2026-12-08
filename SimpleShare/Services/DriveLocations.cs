using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimpleShare.Services;

// The colon makes this namespace disjoint from ordinary shared-folder paths.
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

    public static bool Contains(string path) => path == Root || path.StartsWith(Root + "/", StringComparison.Ordinal);

    public FileEntry[] List() => roots.Keys.Order().Select(name => new FileEntry(name, true, 0, true)).ToArray();

    public (SharedFolder Folder, string RelativePath) Resolve(string path)
    {
        if (!path.StartsWith(Root + "/", StringComparison.Ordinal)) throw new IOException("Open a drive first.");
        var parts = path[(Root.Length + 1)..].Split('/', 2);
        if (!roots.TryGetValue(parts[0], out var location)) throw new IOException("Drive is unavailable.");
        return (new SharedFolder(location), parts.Length == 2 ? parts[1] : "");
    }

    public static string Label(string drive) => drive == "Filesystem" ? "/" : drive + @":\";
}
