using System.Text.Json;
using System.Text.Json.Nodes;
namespace AirToss.Core;

public enum SettingsLoadOrigin { FirstRun, LoadedExisting, MigratedLegacy, FallbackDefaults }

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
    Task SaveAsync(AppSettings settings) => Task.Run(() => Save(settings));
}
public sealed class SettingsStore(string path) : ISettingsStore
{
    public const int MaxSchemaVersion = 3;
    private string? _migrationSource;
    public string? LoadWarning { get; private set; }
    public SettingsLoadOrigin LastLoadOrigin { get; private set; } = SettingsLoadOrigin.LoadedExisting;

    public AppSettings Load()
    {
        LoadWarning = null;
        _migrationSource = null;
        if (!File.Exists(path))
        {
            LastLoadOrigin = SettingsLoadOrigin.FirstRun;
            return NormalizeLoaded(new AppSettings(), LastLoadOrigin);
        }
        try
        {
            var text = File.ReadAllText(path);
            var json = JsonNode.Parse(text) as JsonObject ?? throw new JsonException(L.Z("Configuration must be a JSON object."));
            var version = json["schema_version"]?.GetValue<int>() ?? 1;
            if (version > MaxSchemaVersion)
            {
                throw new NotSupportedException(L.Z(
                    "检测到更高版本软件写入的配置（schema_version={0}，max_supported={1}）。原文件未做任何修改，请升级软件后再使用。 (schema_version={0}, max_supported={1})",
                    version, MaxSchemaVersion));
            }
            int originalVersion = version;
            if (version < 2)
            {
                if (json["receivers"] is JsonObject receivers)
                    foreach (var value in receivers.Select(p => p.Value).OfType<JsonObject>())
                        if (value["auto_connect"]?.GetValue<bool>() == false) value["auto_connect"] = null;
                if (json["capture_mode"]?.GetValue<string>() == "virtual")
                {
                    json["capture_mode"] = "endpoint";
                    json["capture_endpoint"] = json["virtual_output_device"]?.DeepClone() ?? json["capture_endpoint"]?.DeepClone();
                }
                // Old versions allowed a wider legacy buffer range; native targets are 0–2000 ms.
                ClampBuffer(json);
                if (json["receivers"] is JsonObject items)
                    foreach (var value in items.Select(p => p.Value).OfType<JsonObject>()) ClampBuffer(value);
                version = 2;
            }
            if (version < 3)
            {
                json["schema_version"] = MaxSchemaVersion;
                version = MaxSchemaVersion;
            }
            if (originalVersion < MaxSchemaVersion) _migrationSource = text;
            var settings = json.Deserialize<AppSettings>(AppSettings.JsonOptions) ?? throw new JsonException(L.Get("Empty configuration."));
            settings.SchemaVersion = MaxSchemaVersion;
            LastLoadOrigin = originalVersion < MaxSchemaVersion ? SettingsLoadOrigin.MigratedLegacy : SettingsLoadOrigin.LoadedExisting;
            return NormalizeLoaded(settings, LastLoadOrigin);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LoadWarning = L.Format("Could not read the previous configuration: {0} The original will be backed up.", error.Message);
            LastLoadOrigin = SettingsLoadOrigin.FallbackDefaults;
            try
            {
                if (File.Exists(path)) _migrationSource = File.ReadAllText(path);
            }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException)
            {
            }
            return NormalizeLoaded(new AppSettings(), LastLoadOrigin);
        }
    }

    public static AppSettings NormalizeLoaded(AppSettings loaded, SettingsLoadOrigin origin)
    {
        loaded.Receivers ??= [];
        loaded.Receivers = loaded.Receivers.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        loaded.ManualReceivers ??= [];
        loaded.StereoGroups ??= [];
        loaded.SchemaVersion = MaxSchemaVersion;
        if (origin == SettingsLoadOrigin.FirstRun)
        {
            loaded.SyncWindowsVolume = true;
            loaded.ForceReconnect = true;
            loaded.OutputFadeMs = 80;
        }
        return loaded;
    }

    private static void ClampBuffer(JsonObject json)
    {
        if (json["custom_buffer_ms"] is JsonValue value && value.TryGetValue<int>(out var ms)) json["custom_buffer_ms"] = Math.Clamp(ms, 0, 2000);
    }

    public static string BackupIncompatibleFile(string filePath)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("Configuration file does not exist.", filePath);
        var json = JsonNode.Parse(File.ReadAllText(filePath)) as JsonObject;
        int version = json?["schema_version"]?.GetValue<int>() ?? 1;
        if (version <= MaxSchemaVersion) throw new InvalidOperationException("Configuration schema version is already supported.");
        string backup = filePath + ".incompatible-v" + version + "-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".bak";
        File.Move(filePath, backup);
        return backup;
    }

    public void Save(AppSettings settings)
    {
        settings.SchemaVersion = MaxSchemaVersion;
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(settings, AppSettings.JsonOptions));
        if (_migrationSource is not null)
        {
            var backup = path + ".pre-migration.bak";
            if (!File.Exists(backup)) AtomicFile.WriteAllText(backup, _migrationSource);
            _migrationSource = null;
        }
    }
}
