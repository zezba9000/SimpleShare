using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace SimpleShare.Services;

public sealed record ShareSettings
{
    public bool AutoAccept { get; init; }
    public bool InternetMode { get; init; }
    public string Folder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SimpleShare");
    private static string Location => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimpleShare", "settings.json");

    public static async Task<ShareSettings> LoadAsync()
    {
        if (File.Exists(Location))
        {
            var saved = JsonSerializer.Deserialize<ShareSettings>(await File.ReadAllTextAsync(Location));
            if (saved is null || !Path.IsPathFullyQualified(saved.Folder)) throw new InvalidDataException("Invalid shared folder setting.");
            return saved;
        }
        var settings = new ShareSettings();
        Directory.CreateDirectory(settings.Folder);
        return settings;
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
