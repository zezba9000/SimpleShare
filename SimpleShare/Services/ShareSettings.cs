using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace SimpleShare.Services;

public sealed record ShareSettings
{
    public bool AutoAccept { get; init; }
    public bool InternetMode { get; init; }
    // Absent in older settings: keep their existing full-drive access.
    public bool SharedFoldersOnly { get; init; }
    public string[] SharedFolders { get; init; } = [];
    private static string Location => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimpleShare", "settings.json");

    public static async Task<ShareSettings> LoadAsync()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<ShareSettings>(await File.ReadAllTextAsync(Location));
            if (saved?.SharedFolders == null || Array.Exists(saved.SharedFolders, p => p == null || !Path.IsPathFullyQualified(p)))
                throw new InvalidDataException("Invalid SimpleShare settings.");
            return saved;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public async Task SaveAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
        var temporary = Location + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, Location, true);
        }
        finally { File.Delete(temporary); }
    }
}
