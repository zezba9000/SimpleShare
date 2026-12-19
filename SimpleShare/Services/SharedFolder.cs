using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SimpleShare.Services;

public sealed record FileEntry(string Name, bool IsFolder, long Size, bool IsDrive = false)
{
    public string DisplayName => IsDrive ? DriveLocations.Label(Name) : Name;

    public static FileEntry[] Filter(FileEntry[] entries, string? search)
    {
        var query = search?.Trim();
        return string.IsNullOrEmpty(query) ? entries :
            entries.Where(entry => entry.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public string Detail => IsDrive ? "Drive" : IsFolder ? "Folder" : Size switch
    {
        < 1024 => $"{Size:N0} B",
        < 1048576 => $"{Size / 1024d:N1} KB",
        _ => $"{Size / 1048576d:N1} MB"
    };
}

public sealed class SharedFolder
{
    private const string PartialPrefix = ".simpleshare-part-";
    private readonly bool checkAncestors;
    public string Root { get; }

    public SharedFolder(string root, bool checkAncestors = false)
    {
        Root = Path.GetFullPath(root);
        this.checkAncestors = checkAncestors;
        CheckRoot();
        if (!Directory.Exists(Root)) throw new DirectoryNotFoundException($"Folder is unavailable: {Root}");
    }

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." ||
            name.EndsWith('.') || name.EndsWith(' ') || name.Any(char.IsControl) ||
            name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            name.StartsWith(PartialPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unsupported file or folder name.");

        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
             "0123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("Reserved device name.");
    }

    public static string Child(string parent, string name)
    {
        ValidateName(name);
        return parent.Length == 0 ? name : $"{parent}/{name}";
    }

    public static string Parent(string path)
    {
        int separator = path.LastIndexOf('/');
        return separator < 0 ? "" : path[..separator];
    }

    private static void RequireNoLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked files and folders cannot be shared.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private void CheckRoot()
    {
        RequireNoLink(Root);
        if (checkAncestors)
            for (var parent = Directory.GetParent(Root); parent != null; parent = parent.Parent)
                RequireNoLink(parent.FullName);
    }

    private string Resolve(string path, bool allowRoot = false)
    {
        CheckRoot();
        if (allowRoot && path == "") return Root;
        if (path is null || path.Length > 4096) throw new InvalidDataException("Invalid shared path.");
        string current = Root;
        foreach (var part in path.Split('/'))
        {
            ValidateName(part);
            current = Path.Combine(current, part);
            RequireNoLink(current);
        }
        return current;
    }

    public FileEntry[] List(string path, CancellationToken token)
    {
        var entries = new List<FileEntry>();
        foreach (var item in new DirectoryInfo(Resolve(path, true)).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            try { ValidateName(item.Name); }
            catch (InvalidDataException) { continue; }
            entries.Add(new(item.Name, item is DirectoryInfo, item is FileInfo file ? file.Length : 0));
            if (entries.Count > 8192) throw new IOException("This folder exceeds the 8,192-entry listing limit.");
        }
        return entries.OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void CreateFolder(string path) => Directory.CreateDirectory(Resolve(path));

    public void CreateNewFolder(string directory, string name)
    {
        var parent = Resolve(directory, allowRoot: true);
        var target = Resolve(Child(directory, name));
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("The destination folder is unavailable.");
        if (Path.Exists(target)) throw new IOException($"Already exists: {name}");
        Directory.CreateDirectory(target);
    }

    internal string ResolveItem(string path, bool folder)
    {
        var item = Resolve(path);
        if (File.GetAttributes(item).HasFlag(FileAttributes.Directory) != folder)
            throw new IOException("The selected item changed. Refresh the folder and try again.");
        return item;
    }

    public void Rename(string path, bool folder, string newName)
    {
        var from = ResolveItem(path, folder);
        var to = Resolve(Child(Parent(path), newName));
        if (from == to) return;
        if (folder) Directory.Move(from, to);
        else File.Move(from, to);
    }

    public void MoveTo(string path, bool folder, SharedFolder destination, string directory = "")
    {
        var from = ResolveItem(path, folder);
        var to = destination.Resolve(Child(directory, Path.GetFileName(from)));
        if (Path.Exists(to)) throw new IOException($"Already exists: {Path.GetFileName(from)}");
        if (folder) Directory.Move(from, to);
        else File.Move(from, to);
    }

    public void Delete(string path, bool folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var item = ResolveItem(path, folder);
        if (!folder)
        {
            File.Delete(item);
            return;
        }

        // Never follow links or silently remove entries hidden from the file browser.
        foreach (var child in new DirectoryInfo(item).EnumerateFileSystemInfos())
            Delete(Child(path, child.Name), child is DirectoryInfo, token);
        token.ThrowIfCancellationRequested();
        Directory.Delete(Resolve(path));
    }

    public FileStream OpenRead(string path) =>
        new(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);

    public IncomingFile CreateFile(string path)
    {
        var target = Resolve(path);
        if (Path.Exists(target)) throw new IOException($"Already exists: {path}");
        var temp = Path.Combine(Path.GetDirectoryName(target)!, PartialPrefix + Guid.NewGuid().ToString("N"));
        return new IncomingFile(temp, () => Resolve(path));
    }

    public sealed class IncomingFile(string temporaryPath, Func<string> destination) : IDisposable
    {
        public FileStream Stream { get; } = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        private bool committed;

        public void Commit()
        {
            Stream.Dispose();
            File.Move(temporaryPath, destination());
            committed = true;
        }

        public void Dispose()
        {
            Stream.Dispose();
            if (!committed) File.Delete(temporaryPath);
        }
    }
}
