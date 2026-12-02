using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SinansVideoEncoder;

public enum PictureQuality { High, MediumHigh, Medium }
public enum JobStatus { Queued, Running, Complete, Cancelled, Failed }

public sealed record Preset(string Name, int Height, PictureQuality Quality, bool Stabilize)
{
    [JsonIgnore] public string Detail => $"{Resolution(Height)}  ·  {QualityLabel(Quality)}{(Stabilize ? "  ·  Stabilize" : "")}";
    public static string Resolution(int height) => height == 2160 ? "4K" : $"{height}p";
    public static string QualityLabel(PictureQuality quality) => quality == PictureQuality.MediumHigh ? "Medium-high" : quality.ToString();
    public static List<Preset> Defaults() =>
    [
        new("Archive", 1440, PictureQuality.MediumHigh, false),
        new("Steady archive", 1440, PictureQuality.MediumHigh, true),
        new("Everyday HD", 1080, PictureQuality.MediumHigh, false),
        new("Smaller HD", 1080, PictureQuality.Medium, false),
        new("GoPro resize", 1440, PictureQuality.Medium, false),
        new("Compact", 720, PictureQuality.Medium, false),
        new("Full 4K", 2160, PictureQuality.High, false),
    ];
}

public sealed class Job : INotifyPropertyChanged
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Source { get; init; } = "";
    public Preset Preset { get; init; } = Preset.Defaults()[0];
    private JobStatus status;
    private double progress;
    private string detail = "";
    private string? output;
    public JobStatus Status { get => status; set => Change(ref status, value); }
    public double Progress { get => progress; set => Change(ref progress, value); }
    public string Detail { get => detail; set => Change(ref detail, value); }
    public string? Output { get => output; set => Change(ref output, value); }
    [JsonIgnore] public string FileName => Path.GetFileName(Source);
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Change<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }
}

public sealed record AppState(List<Preset> Presets, List<Job> Jobs, bool Paused)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public static AppState Load(string file) => File.Exists(file)
        ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(file), Options) ?? throw new InvalidDataException("Empty queue settings.")
        : new(Preset.Defaults(), [], false);
    public void Save(string file)
    {
        var temp = file + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
        File.Move(temp, file, overwrite: true);
    }
}
