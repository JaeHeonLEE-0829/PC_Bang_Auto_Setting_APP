using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum AutomationStage { Setup, Address, Identifier, Password, Extension, LoginEvidence, LoginWait }

/// <summary>Only enums, counts and numeric versions cross this boundary. Never accepts UI text, URLs or exceptions.</summary>
public static class AutomationDiagnostics
{
    public const int MaxBytes = 262_144;
    private static readonly object Gate = new();
    public static string VersionOnly(string? version) => version != null && Regex.IsMatch(version, @"\A[0-9]{1,5}(\.[0-9]{1,5}){1,3}(\+[0-9a-f]{7,64})?\z")
        ? version.Split('+')[0] : "unknown";

    public static string Serialize(string? appVersion, string? browserVersion, AutomationStage stage, BrowserRule rule,
        AutomationFailure failure, int attempt, int candidates) => JsonSerializer.Serialize(new
        {
            schema = 1, app = VersionOnly(appVersion), browser = VersionOnly(browserVersion),
            stage = Enum.IsDefined(stage) ? stage.ToString() : "unknown",
            rule = Enum.IsDefined(rule) ? rule.ToString() : "unknown",
            category = Enum.IsDefined(failure) ? failure.ToString() : "unknown",
            attempt = Math.Clamp(attempt, 0, 1000), candidates = Math.Clamp(candidates, 0, 10000)
        });

    public static bool Append(string sessionPath, string? browserExecutable, AutomationStage stage, BrowserRule rule,
        AutomationFailure failure, int attempt = 1, int candidates = 0)
    {
        try
        {
            string browserVersion = "unknown";
            if (browserExecutable != null) browserVersion = FileVersionInfo.GetVersionInfo(browserExecutable).FileVersion ?? "unknown";
            string record = Serialize(typeof(AutomationDiagnostics).Assembly.GetName().Version?.ToString(), browserVersion, stage, rule, failure, attempt, candidates);
            lock (Gate)
            {
                Directory.CreateDirectory(sessionPath);
                string path = PathSafety.Child(sessionPath, "automation-diagnostics.jsonl");
                // Bounded local log. A full/locked disk must not make an automation step fail.
                if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(record) + 2 > MaxBytes) return false;
                File.AppendAllText(path, record + Environment.NewLine, new UTF8Encoding(false));
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { return false; }
    }
}
