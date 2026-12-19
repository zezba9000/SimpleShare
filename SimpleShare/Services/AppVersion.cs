using System;

namespace SimpleShare.Services;

internal static class AppVersion
{
    // The release tooling sets the project's Version to MAJOR.MINOR.PATCH.
    public static readonly string Current = typeof(AppVersion).Assembly.GetName().Version!.ToString(3);

    public static string Mismatch(string? client, string? host) =>
        client is null || host is null
            ? $"The {(client is null ? "connecting device" : "host")} did not report its version. Install the same updated SimpleShare build on both devices, even if the title bars match."
            : $"SimpleShare versions must match. Connecting device: {Display(client)}; host: {Display(host)}. Install the same version on both devices.";

    private static string Display(string? value) =>
        value is { Length: <= 17 } && Version.TryParse(value, out var version) && value == version.ToString() ? value : "unknown";
}
