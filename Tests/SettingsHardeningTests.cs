using AirToss.Core;
using Xunit;
namespace AirToss.Tests;

public sealed class SettingsHardeningTests
{
    [Fact]
    public void UserChoicesSurviveTwoLoadSaveCycles()
    {
        var directory = NewDirectory();
        var path = Path.Combine(directory, "config.json");
        try
        {
            File.WriteAllText(path, """{"schema_version":2,"mute_while_streaming":false,"capture_mode":"endpoint","capture_endpoint":"device-endpoint-42","sync_windows_volume":false,"windows_master_volume":false,"extra_custom":{"keep":1}}""");
            for (int cycle = 0; cycle < 2; cycle++)
            {
                var store = new SettingsStore(path);
                var loaded = store.Load();
                Assert.False(loaded.MuteWhileStreaming);
                Assert.False(loaded.SyncWindowsVolume);
                Assert.False(loaded.WindowsMasterVolume);
                Assert.Equal("endpoint", loaded.CaptureMode);
                Assert.Equal("device-endpoint-42", loaded.CaptureEndpoint);
                Assert.Equal(SettingsStore.MaxSchemaVersion, loaded.SchemaVersion);
                store.Save(loaded);
            }
            var third = new SettingsStore(path).Load();
            Assert.False(third.MuteWhileStreaming);
            Assert.Equal("device-endpoint-42", third.CaptureEndpoint);
            Assert.Equal(1, third.Extra!["extra_custom"].GetProperty("keep").GetInt32());
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void FirstRunDefaultsOnlyWhenMissingAndMigratedLegacyKeepsChoices()
    {
        var directory = NewDirectory();
        var path = Path.Combine(directory, "config.json");
        try
        {
            var freshStore = new SettingsStore(path);
            var fresh = freshStore.Load();
            Assert.Equal(SettingsLoadOrigin.FirstRun, freshStore.LastLoadOrigin);
            Assert.True(fresh.SyncWindowsVolume);
            Assert.True(fresh.ForceReconnect);
            Assert.Equal(80, fresh.OutputFadeMs);

            var legacyRoot = Path.Combine(directory, "legacy");
            var targetRoot = Path.Combine(directory, "migrated");
            Directory.CreateDirectory(legacyRoot);
            File.WriteAllText(
                Path.Combine(legacyRoot, "config.json"),
                "{\"schema_version\":1,\"mute_while_streaming\":false,\"sync_windows_volume\":false,\"capture_mode\":\"endpoint\",\"capture_endpoint\":\"legacy-cable\"}");
            LegacyMigration.MigrateFromWinPod(legacyRoot, targetRoot);
            var migratedPath = Path.Combine(targetRoot, "config.json");
            Assert.True(File.Exists(migratedPath));
            var migratedStore = new SettingsStore(migratedPath);
            var migrated = migratedStore.Load();
            Assert.Equal(SettingsLoadOrigin.MigratedLegacy, migratedStore.LastLoadOrigin);
            Assert.False(migrated.MuteWhileStreaming);
            Assert.False(migrated.SyncWindowsVolume);
            Assert.Equal("endpoint", migrated.CaptureMode);
            Assert.Equal("legacy-cable", migrated.CaptureEndpoint);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void AtomicFileKeepsOldTargetAndPrimaryException()
    {
        var directory = NewDirectory();
        var path = Path.Combine(directory, "config.json");
        try
        {
            File.WriteAllText(path, "{\"old\":true}");
            var hooks = new AtomicFileHooks(
                Commit: (temp, target) => new IOException("primary commit failure"),
                CleanupTemp: temp => throw new UnauthorizedAccessException("cleanup mask error"));
            var error = Assert.Throws<IOException>(() => AtomicFile.WriteAllText(path, "{\"new\":true}", hooks));
            Assert.Equal("primary commit failure", error.Message);
            Assert.Equal("{\"old\":true}", File.ReadAllText(path));

            AtomicFile.WriteAllText(path, "{\"new\":true,\"unicode\":\"中文\"}");
            Assert.Equal("{\"new\":true,\"unicode\":\"中文\"}", File.ReadAllText(path));
            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void VolumeDebounceAndRestorePredicate()
    {
        var debouncer = new VolumeWriteDebouncer();
        int writes = 0;
        for (long now = 0; now <= 3000; now += 25)
        {
            debouncer.MarkDirty(now);
            if (debouncer.ShouldFlush(now)) { debouncer.MarkFlushed(now); writes++; }
        }
        Assert.InRange(writes, 1, 8);
        Assert.True(VolumeRecoveryPolicy.ShouldRestore(0.5f, false, 0.501f, false));
        Assert.False(VolumeRecoveryPolicy.ShouldRestore(0.6f, false, 0.5f, false));
        Assert.False(VolumeRecoveryPolicy.ShouldRestore(0.5f, true, 0.5f, false));
    }

    [Fact]
    public void RuntimeCaptureEndpointDoesNotOverwriteUserCapturePreference()
    {
        var dir = NewDirectory();
        var path = Path.Combine(dir, "config.json");
        try
        {
            var settings = new AppSettings { CaptureMode = "loopback", CaptureEndpoint = "preferred-speaker" };
            settings.RuntimeCaptureEndpoint = "vb-cable-runtime";
            Assert.Equal("vb-cable-runtime", settings.EffectiveEndpoint);
            var clone = settings.Clone();
            Assert.Equal("loopback", clone.CaptureMode);
            Assert.Equal("preferred-speaker", clone.CaptureEndpoint);
            Assert.Equal("vb-cable-runtime", clone.EffectiveEndpoint);

            var store = new SettingsStore(path);
            store.Save(settings);
            Assert.DoesNotContain("vb-cable-runtime", File.ReadAllText(path));
            var reloaded = new SettingsStore(path).Load();
            Assert.Equal("loopback", reloaded.CaptureMode);
            Assert.Equal("preferred-speaker", reloaded.CaptureEndpoint);
            Assert.Null(reloaded.EffectiveEndpoint);
            Assert.Null(reloaded.RuntimeCaptureEndpoint);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "airtoss-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
