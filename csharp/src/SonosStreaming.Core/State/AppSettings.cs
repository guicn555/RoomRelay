using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using SonosStreaming.Core.Audio;
using SonosStreaming.Core.Pipeline;

namespace SonosStreaming.Core.State;

public sealed class AppSettings : IDisposable
{
    private static readonly string DefaultDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RoomRelay");
    private string _directory = DefaultDirectory;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Timer _saveDebounceTimer;
    private readonly Lock _saveLock = new();
    private bool _disposed;

    public float GainL { get; set; } = 1.0f;
    public float GainR { get; set; } = 1.0f;
    public float Volume { get; set; } = 1.0f;
    public float Balance { get; set; } = 0.0f;
    public float EqLowDb { get; set; } = 0.0f;
    public float EqMidDb { get; set; } = 0.0f;
    public float EqHighDb { get; set; } = 0.0f;
    public float DelayMsL { get; set; } = 0.0f;
    public float DelayMsR { get; set; } = 0.0f;
    public bool MutePcOutput { get; set; } = true;
    public string? LocalBindAddress { get; set; }
    public string? LastSpeakerUdn { get; set; }
    public StreamingFormat StreamingFormat { get; set; } = StreamingFormat.Aac256;
    public StreamingLatencyMode LatencyMode { get; set; } = StreamingLatencyMode.Stable;
    public string? LastProcessName { get; set; }
    public List<AppProcessPreference> ProcessPreferences { get; set; } = new();
    public ThemePreference ThemePreference { get; set; } = ThemePreference.System;
    public List<ManualSpeakerEndpoint> ManualSpeakerEndpoints { get; set; } = new();

    public AppSettings()
    {
        _saveDebounceTimer = new Timer(_ => FlushSave(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public AppSettings(string directory) : this() => _directory = directory;

    public static AppSettings Load(string? directory = null)
    {
        directory ??= DefaultDirectory;
        var path = Path.Combine(directory, "settings.json");
        try
        {
            if (!File.Exists(path)) return new AppSettings(directory);
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();
            settings._directory = directory;
            settings.ManualSpeakerEndpoints ??= [];
            settings.ProcessPreferences ??= [];

            // Retire L16 PCM (issue #32). Sonos never supported audio/L16, so a
            // settings file carrying it would otherwise leave the user on a
            // format that plays nothing, with no indication why.
            if (settings.StreamingFormat == StreamingFormat.L16Pcm)
            {
                Log.Information("Migrating retired L16 PCM format to WAV PCM; Sonos does not support audio/L16 (issue #32)");
                settings.StreamingFormat = StreamingFormat.WavPcm;
            }
            foreach (var pref in settings.ProcessPreferences)
                pref.StreamingFormat = pref.StreamingFormat.Normalize();

            return settings;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load settings");
            return new AppSettings(directory);
        }
    }

    /// <summary>
    /// Schedules a save after a 500 ms debounce. Callers can invoke this
    /// freely (e.g. on every slider tick) without flooding the disk.
    /// </summary>
    public void Save()
    {
        if (_disposed) return;
        _saveDebounceTimer.Change(TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
    }

    private void FlushSave()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var json = JsonSerializer.Serialize(this, JsonOpts);
                File.WriteAllText(Path.Combine(_directory, "settings.json"), json);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to save settings");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saveDebounceTimer.Dispose();
        FlushSave();
    }
}

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

public sealed record ManualSpeakerEndpoint
{
    public string Ip { get; init; } = "";
    public ushort Port { get; init; } = 1400;
    public string DisplayName => $"{Ip}:{Port}";
}

public sealed record AppProcessPreference
{
    public string ProcessName { get; init; } = "";
    public StreamingFormat StreamingFormat { get; set; } = StreamingFormat.Aac256;
    public StreamingLatencyMode LatencyMode { get; set; } = StreamingLatencyMode.Stable;
}
