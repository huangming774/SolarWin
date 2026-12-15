using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Storage;

namespace SolarWin.Helpers;

/// <summary>
/// String key-value settings that work both packaged (ApplicationData) and unpackaged.
/// Unpackaged processes have no package identity: ApplicationData.Current throws
/// InvalidOperationException, so fall back to a JSON file under %LOCALAPPDATA%\SolarWin.
/// </summary>
public static class SettingsStore
{
    private static readonly object Sync = new();
    private static readonly bool UseApplicationData = ProbeApplicationData();
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SolarWin",
        "settings.json");
    private static ConcurrentDictionary<string, string>? _fileValues;

    public static string? GetString(string key)
    {
        if (UseApplicationData)
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            return values.TryGetValue(key, out var raw) && raw is string s ? s : null;
        }

        return LoadFile().TryGetValue(key, out var value) ? value : null;
    }

    public static void SetString(string key, string value)
    {
        if (UseApplicationData)
        {
            var local = ApplicationData.Current.LocalSettings.Values;
            if (local.TryGetValue(key, out var current) && current is string existing
                && string.Equals(existing, value, StringComparison.Ordinal))
            {
                return;
            }

            local[key] = value;
            return;
        }

        var values = LoadFile();
        if (values.TryGetValue(key, out var existingValue)
            && string.Equals(existingValue, value, StringComparison.Ordinal))
        {
            return;
        }

        lock (Sync)
        {
            if (values.TryGetValue(key, out existingValue)
                && string.Equals(existingValue, value, StringComparison.Ordinal))
            {
                return;
            }

            values[key] = value;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var snapshot = new Dictionary<string, string>(values);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(snapshot, SettingsJsonContext.Default.DictionaryStringString));
            }
            catch (IOException)
            {
                // Best-effort persistence; settings are non-critical.
            }
        }
    }

    private static bool ProbeApplicationData()
    {
        try
        {
            _ = ApplicationData.Current.LocalSettings.Values.Count;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ConcurrentDictionary<string, string> LoadFile()
    {
        if (Volatile.Read(ref _fileValues) is { } loaded)
        {
            return loaded;
        }

        lock (Sync)
        {
            if (_fileValues is not null)
            {
                return _fileValues;
            }

            Dictionary<string, string>? parsed = null;
            try
            {
                if (File.Exists(FilePath))
                {
                    var json = File.ReadAllText(FilePath);
                    parsed = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.DictionaryStringString);
                }
            }
            catch (JsonException)
            {
                // Corrupt file — start fresh.
            }
            catch (IOException)
            {
                // Unreadable file — start fresh.
            }

            var map = parsed is not null
                ? new ConcurrentDictionary<string, string>(parsed)
                : new ConcurrentDictionary<string, string>();
            Volatile.Write(ref _fileValues, map);
            return map;
        }
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class SettingsJsonContext : JsonSerializerContext;
