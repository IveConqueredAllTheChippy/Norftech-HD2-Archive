// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;

namespace BuildArchiver.Gui;

/// <summary>What the window remembers between runs (never the password).</summary>
sealed class Settings
{
    public string Store { get; set; } = "";
    public string Import { get; set; } = "";
    public string User { get; set; } = "";
    public int MaxDownloads { get; set; } = 16;
    public bool CheckForNewBuilds { get; set; } = true;
    public bool RememberSignIn { get; set; } = true;

    /// <summary>null where the system has no settings folder (then nothing is remembered).</summary>
    static string? PathFor()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return dir == "" ? null : Path.Combine(dir, "BuildArchiver", "settings.json");
    }

    public static Settings Load()
    {
        if (PathFor() is not { } path)
            return new Settings();
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Settings();
        }
    }

    public void Save()
    {
        if (PathFor() is not { } path)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // not worth bothering the user
        }
    }
}
