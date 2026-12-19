using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimpleShare.Services;

// The only mapping from peer-supplied names to native paths. A session gets
// either a drive map or a folder map, never both.
public sealed class FileLocations
{
    public const string Home = ":home";
    private readonly Dictionary<string, string> roots;
    public string RootPath { get; }

    internal FileLocations(string rootPath, Dictionary<string, string> roots) =>
        (RootPath, this.roots) = (rootPath, roots);

    public static FileLocations FromSharedFolders(IEnumerable<string> paths)
    {
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("A shared folder needs an absolute path.");
            var location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var name = Path.GetFileName(location);
            if (name.Length == 0)
                name = OperatingSystem.IsWindows() && location.Length >= 2 && location[1] == ':' ? $"Drive {location[0]}" : "Filesystem";
            try { SharedFolder.ValidateName(name); }
            catch (InvalidDataException) { name = "Folder"; }
            var alias = name;
            for (int n = 2; !roots.TryAdd(alias, location); n++)
            {
                var suffix = $" ({n})";
                var length = Math.Min(name.Length, 255 - suffix.Length);
                if (char.IsHighSurrogate(name[length - 1])) length--;
                alias = name[..length] + suffix;
            }
        }
        return new(Home, roots);
    }

    public FileEntry[] List() => roots.Keys.Order(StringComparer.OrdinalIgnoreCase)
        .Select(name => new FileEntry(name, true, 0, IsDrive: RootPath == DriveLocations.Root)).ToArray();

    public (SharedFolder Folder, string RelativePath) Resolve(string path)
    {
        if (!path.StartsWith(RootPath + "/", StringComparison.Ordinal))
            throw new IOException(RootPath == Home ? "Open a shared folder first." : "Open a drive first.");
        var parts = path[(RootPath.Length + 1)..].Split('/', 2);
        if (!roots.TryGetValue(parts[0], out var location)) throw new IOException("Location is not shared or is unavailable.");
        return (new SharedFolder(location, checkAncestors: RootPath == Home), parts.Length == 2 ? parts[1] : "");
    }

    internal (SharedFolder Folder, string RelativePath) ResolveSource(string path, bool folder)
    {
        var source = Resolve(path);
        if (source.RelativePath.Length == 0) throw new IOException("Cannot modify a drive or shared folder root.");
        if (folder && RootPath == Home)
        {
            // A second shared folder may also be reachable through this share.
            var fullPath = source.Folder.ResolveItem(source.RelativePath, true);
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (roots.Values.Any(root => root.Equals(fullPath, comparison) ||
                root.StartsWith(fullPath + Path.DirectorySeparatorChar, comparison)))
                throw new IOException("Cannot modify a folder that is or contains a shared folder root.");
        }
        return source;
    }

    internal void Move(string path, string destination, bool folder)
    {
        var source = ResolveSource(path, folder);
        var target = Resolve(destination);
        var from = source.Folder.ResolveItem(source.RelativePath, folder);
        var to = target.Folder.MoveTarget(target.RelativePath, Path.GetFileName(from));
        if (Path.Exists(to)) throw new IOException($"Already exists: {Path.GetFileName(from)}");
        if (folder) Directory.Move(from, to);
        else File.Move(from, to);
    }

    public static string FromHomeAddress(string address)
    {
        if (address == "~") return Home;
        if (!address.StartsWith("~/", StringComparison.Ordinal)) throw new IOException("Enter a shared path, such as ~/Photos.");
        var path = Home;
        foreach (var part in address[2..].Split('/', StringSplitOptions.RemoveEmptyEntries))
            path = SharedFolder.Child(path, part);
        return path;
    }
}
