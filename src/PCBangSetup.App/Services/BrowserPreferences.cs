using System.Text;
using System.Text.Json.Nodes;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>
/// The dedicated profile never offers to save a password: the question covers the page and takes the keyboard, and a password
/// of the user has no place on this PC. Written only while no browser uses the profile.
/// </summary>
public static class BrowserPreferences
{
    public static void TurnOffPasswordSaving(string profile)
    {
        var file = PathSafety.Child(profile, Path.Combine("Default", "Preferences"));
        var preferences = new JsonObject();
        if (File.Exists(file))
        {
            if (new FileInfo(file).Length > 32 * 1024 * 1024) return;
            // What the browser wrote is kept as it is; a file that can not be read is the browser's to repair.
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject present) return;
            preferences = present;
        }
        preferences["credentials_enable_service"] = false;
        preferences["credentials_enable_autosignin"] = false;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var part = file + ".pcbang.tmp";
        try { File.WriteAllText(part, preferences.ToJsonString(), new UTF8Encoding(false)); File.Move(part, file, true); }
        finally { if (File.Exists(part)) File.Delete(part); }
    }
}
