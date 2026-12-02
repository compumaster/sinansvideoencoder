using System.Globalization;
using System.IO;
using System.Text.Json;

namespace SinansVideoEncoder;

internal sealed record Track(int Index, string Type, string Codec, string Tag, MediaClock Clock,
    long? Start, long? Duration, long? Frames, string? Timecode, string? Creation, int Width, int Height,
    string? Format, int Rotation, double Aspect, bool Attached, string? Range, string? Space, string? Transfer, string? Primaries,
    string? SampleRate, int Channels)
{
    public static Track Parse(JsonElement e)
    {
        string? Text(string name) => e.TryGetProperty(name, out var value) ? value.ToString() : null;
        long? Num(string name) => long.TryParse(Text(name), out var n) ? n : null;
        string? TagValue(string name) => e.TryGetProperty("tags", out var tags) && tags.TryGetProperty(name, out var v) ? v.GetString() : null;
        var clocks = MediaClock.Parse(Text("time_base"));
        var aspect = MediaClock.Parse(Text("sample_aspect_ratio"), ':');
        var rotate = e.TryGetProperty("side_data_list", out var side) ? side.EnumerateArray()
            .Where(item => item.TryGetProperty("rotation", out _)).Select(item => item.GetProperty("rotation").GetInt32()).FirstOrDefault() : 0;
        bool attached = e.TryGetProperty("disposition", out var disposition) && disposition.TryGetProperty("attached_pic", out var flag) && flag.GetInt32() != 0;
        return new((int)Num("index")!.Value, Text("codec_type") ?? "", Text("codec_name") ?? "", Text("codec_tag_string") ?? "",
            clocks, Num("start_pts"), Num("duration_ts"), Num("nb_frames"), TagValue("timecode"), TagValue("creation_time"),
            (int)(Num("width") ?? 0), (int)(Num("height") ?? 0), Text("pix_fmt"), rotate, aspect.Valid ? aspect.Seconds(1) : 1,
            attached, Known("color_range"), Known("color_space"), Known("color_transfer"), Known("color_primaries"), Text("sample_rate"), (int)(Num("channels") ?? 0));

        string? Known(string name) => Text(name) is { } value && value != "unknown" && value != "unspecified" ? value : null;
    }
}

internal readonly record struct MediaClock(int Numerator, int Denominator)
{
    public bool Valid => Numerator > 0 && Denominator > 0;
    public double Seconds(long ticks) => (double)ticks * Numerator / Denominator;
    public static MediaClock Parse(string? input, char delimiter = '/')
    {
        var fields = input?.Split(delimiter);
        return fields is [var first, var second] && int.TryParse(first, out var n) && int.TryParse(second, out var d)
            ? new(n, d) : default;
    }
}

internal sealed record MediaInfo(Track Video, List<Track> Tracks, double Duration, Dictionary<string, string> Tags, int Chapters)
{
    public static MediaInfo Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var tracks = root.GetProperty("streams").EnumerateArray().Select(Track.Parse).ToList();
        var video = tracks.FirstOrDefault(track => track.Type == "video" && !track.Attached && track.Width > 0 && track.Height > 0)
            ?? throw new InvalidDataException("No playable video track found.");
        var format = root.GetProperty("format");
        double.TryParse(format.TryGetProperty("duration", out var length) ? length.GetString() : null, NumberStyles.Float,
            CultureInfo.InvariantCulture, out var duration);
        var tags = format.TryGetProperty("tags", out var tagData)
            ? tagData.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);
        return new(video, tracks, duration, tags, root.GetProperty("chapters").GetArrayLength());
    }

    public static (int Width, int Height) Fit(Track video, int resolution)
    {
        var width = video.Width * video.Aspect;
        double height = video.Height;
        if (Math.Abs(video.Rotation % 180) == 90) (width, height) = (height, width);
        var box = resolution * 16.0 / 9;
        var scale = width >= height ? Math.Min(box / width, resolution / height) : Math.Min(resolution / width, box / height);
        scale = Math.Min(1, scale);
        return (Even(width * scale), Even(height * scale));
    }

    private static int Even(double dimension) => Math.Max(2, 2 * (int)Math.Round(dimension / 2));
}
