using System.Globalization;
using System.IO;

namespace SinansVideoEncoder;

internal sealed record MediaProgress(double Percent, string Stage);
internal readonly record struct FileStamp(long Length, DateTime Write, DateTime Creation)
{
    public static FileStamp Get(string path)
    {
        var info = new FileInfo(path);
        return new(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    }
}
internal sealed record VerifiedMedia(string Output, FileStamp SourceStamp, FileStamp OutputStamp, string? Note)
{
    public void RemoveOriginal(string source)
    {
        if (Note is not null || new FileInfo(source).LinkTarget is not null || new FileInfo(Output).LinkTarget is not null ||
            StringComparer.OrdinalIgnoreCase.Equals(source, Output) || FileStamp.Get(source) != SourceStamp || FileStamp.Get(Output) != OutputStamp)
            throw new IOException("A file changed or is not eligible for deletion.");
        File.Delete(source);
    }
}

internal sealed class MediaEngine
{
    private static readonly string[] BaseArgs = ["-nostdin", "-hide_banner", "-loglevel", "warning", "-xerror", "-filter_threads", "2"];
    private static readonly string[] Cuda = ["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"];
    private readonly string ffmpeg, ffprobe, data;
    private bool? nvenc;

    public MediaEngine(string root, string data)
    {
        this.data = data;
        ffmpeg = Path.Combine(root, "tools", "ffmpeg", "ffmpeg.exe");
        ffprobe = Path.Combine(root, "tools", "ffmpeg", "ffprobe.exe");
        if (!File.Exists(ffmpeg) || !File.Exists(ffprobe)) throw new FileNotFoundException("Bundled FFmpeg and ffprobe were not found in tools/ffmpeg.");
    }

    public async Task<VerifiedMedia> EncodeAsync(Job job, IProgress<MediaProgress> progress, CancellationToken token)
    {
        var stamp = FileStamp.Get(job.Source);
        var source = await Probe(job.Source, token);
        var (width, height) = MediaInfo.Fit(source.Video, job.Preset.Height);
        var extension = Path.GetExtension(job.Source).ToLowerInvariant() switch { ".mp4" or ".m4v" => ".mp4", ".mov" => ".MOV", _ => ".mkv" };
        var folder = Path.GetDirectoryName(job.Source)!;
        var stem = $"{Path.GetFileNameWithoutExtension(job.Source)} - {(job.Preset.Stabilize ? "Stabilized " : "")}{Preset.Resolution(job.Preset.Height)}";
        var partial = Path.Combine(folder, $".sve-{job.Id:N}.partial{extension}");
        var work = Path.Combine(data, "work", job.Id.ToString("N"));
        var log = Path.Combine(data, "logs", job.Id.ToString("N") + ".log");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        await File.WriteAllTextAsync(log, $"{job.Source}{Environment.NewLine}{job.Preset.Detail}{Environment.NewLine}", token);
        var mov = extension is ".mp4" or ".MOV";
        var audio = source.Tracks.Where(t => t.Type == "audio").ToArray();
        var subtitles = source.Tracks.Where(t => t.Type == "subtitle" && (!mov || t.Codec == "mov_text")).ToArray();
        var telemetry = mov ? source.Tracks.Where(t => t.Tag == "gpmd").ToArray() : [];
        var timecode = source.Tracks.FirstOrDefault(t => t.Tag == "tmcd");
        var supported = new HashSet<int>(audio.Concat(subtitles).Concat(telemetry).Select(t => t.Index)) { source.Video.Index };
        if (mov && timecode?.Timecode is not null) supported.Add(timecode.Index);
        string? note = source.Tracks.Any(t => !supported.Contains(t.Index)) ? "some auxiliary tracks could not be copied" : null;
        if (source.Video.Transfer is "smpte2084" or "arib-std-b67") note ??= "HDR mastering metadata was not verified";
        if (source.Video.Rotation is not (0 or 90 or -90 or 180 or -180))
            throw new InvalidDataException("Unsupported display rotation; original kept.");
        try
        {
            DeletePartial(partial);
            var hardware = await HaveNvenc(token);
            var gpuScale = hardware && source.Video.Rotation == 0 && source.Video.Codec is "h264" or "hevc"
                && source.Video.Format is "yuv420p" or "yuvj420p" or "yuv420p10le" or "nv12" or "p010le";
            if (job.Preset.Stabilize) await Analyze(gpuScale);
            try { await Encode(hardware, gpuScale); }
            catch (MediaToolException ex) when (hardware && IsHardwareFailure(ex.Message))
            {
                DeletePartial(partial);
                progress.Report(new(0, "GPU unavailable • using CPU"));
                await Encode(false, false);
            }
            progress.Report(new(91, "Checking timestamps, audio and auxiliary tracks"));
            var timing = await Verify(source, partial, width, height, audio, subtitles, telemetry, mov ? timecode : null, job.Source, token);
            note ??= timing;
            await VerifyDecode(partial, source, progress, token);
            token.ThrowIfCancellationRequested();
            if (FileStamp.Get(job.Source) != stamp) throw new IOException("The source changed while it was being processed.");
            // File.Move without overwrite is the committed state transition. A same-name export gets a numbered suffix.
            for (var n = 1; ; n++)
            {
                var path = Path.Combine(folder, stem + (n == 1 ? "" : $" ({n})") + extension);
                try
                {
                    File.Move(partial, path);
                    return new(path, stamp, FileStamp.Get(path), note);
                }
                catch (IOException) when (File.Exists(path)) { }
            }
        }
        finally
        {
            DeletePartial(partial);
            foreach (var name in new[] { "local.trf", "motion.trf" }) DeletePartial(Path.Combine(work, name));
            try { Directory.Delete(work); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        async Task Analyze(bool gpu)
        {
            // Exactly 2x in each direction keeps the local-motion coordinates in the same frame of reference.
            var factor = width % 4 == 0 && height % 4 == 0 && Math.Min(width, height) >= 480 ? 2 : 1;
            var filter = Resize(source.Video, width / factor, height / factor, gpu, cpuOutput: true, eightBit: true)
                + ",vidstabdetect=shakiness=6:accuracy=10:stepsize=6:mincontrast=0.20:fileformat=ascii:result=local.trf";
            string[] args = ["-i", job.Source, "-map", $"0:{source.Video.Index}", "-an", "-vf", filter,
                "-fps_mode", "passthrough", "-enc_time_base", "demux", "-f", "null", "NUL"];
            try { await RunProgress(gpu ? [.. Cuda, .. args] : args, work, log, "Analyzing shake", 0, 29, source.Duration, progress, token); }
            catch (MediaToolException ex) when (gpu && IsHardwareFailure(ex.Message)) { await Analyze(false); return; }
            var tracked = MotionTrack.Prepare(Path.Combine(work, "local.trf"), Path.Combine(work, "motion.trf"), factor, token);
            if (source.Video.Frames is { } count && tracked != count)
                throw new InvalidDataException($"Tracked {tracked} of {count} video frames.");
        }

        async Task Encode(bool hardware, bool gpu)
        {
            var eightBit = job.Preset.Stabilize || source.Video.Format is not ("p010le" or "yuv420p10le");
            var filter = Resize(source.Video, width, height, gpu, !hardware || job.Preset.Stabilize, eightBit);
            if (job.Preset.Stabilize)
            {
                var shift = Math.Clamp((int)(Math.Min(width, height) * 0.024), 1, 120);
                filter += $",vidstabtransform=input=motion.trf:optalgo=gauss:smoothing=25:optzoom=0:zoom=8:maxshift={shift}:maxangle=0.015:crop=black";
            }
            var quality = job.Preset.Quality switch { PictureQuality.High => 18, PictureQuality.MediumHigh => 22, _ => 25 };
            var args = new List<string>(BaseArgs) { "-n" };
            if (gpu) args.AddRange(Cuda);
            args.AddRange(["-i", job.Source, "-map", $"0:{source.Video.Index}"]);
            foreach (var track in audio.Concat(subtitles).Concat(telemetry)) args.AddRange(["-map", $"0:{track.Index}"]);
            args.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-c:a", "copy", "-c:s", "copy", "-c:d", "copy", "-vf", filter,
                "-fps_mode", "passthrough", "-enc_time_base", "demux", "-c:v", hardware ? "hevc_nvenc" : "libx265", "-profile:v", "main10"]);
            if (hardware)
            {
                args.AddRange(["-preset", job.Preset.Quality == PictureQuality.High ? "p6" : "p5", "-rc", "vbr", "-cq", $"{quality}", "-b:v", "0", "-spatial-aq", "1", "-rc-lookahead", "16"]);
                if (eightBit) args.AddRange(["-highbitdepth", "1"]);
            }
            else args.AddRange(["-preset", "fast", "-crf", $"{quality}", "-pix_fmt", "yuv420p10le", "-x265-params", "pools=6:frame-threads=3:log-level=error"]);
            if (source.Video.Clock.Valid && source.Video.Clock.Seconds(1) >= 1.0 / 1000) args.AddRange(["-bf", "0"]);
            if (mov)
            {
                args.AddRange(["-tag:v", "hvc1", "-movflags", "+faststart+use_metadata_tags"]);
                if (source.Video.Clock.Numerator == 1)
                    args.AddRange(["-video_track_timescale", $"{source.Video.Clock.Denominator}", "-movie_timescale", $"{Math.Max(30000, source.Video.Clock.Denominator)}"]);
                if (timecode?.Timecode is { } tc) args.AddRange(["-timecode", tc]);
            }
            args.Add(partial);
            var start = job.Preset.Stabilize ? 30 : 0;
            await RunProgress(args, work, log, hardware ? "Encoding • NVIDIA" : "Encoding • CPU", start, 90 - start, source.Duration, progress, token, hasBase: true);
            if (job.Preset.Stabilize)
            {
                var warnings = await File.ReadAllTextAsync(log, token);
                if (warnings.Contains("not enough transforms", StringComparison.OrdinalIgnoreCase) || warnings.Contains("cannot parse localmotion", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("FFmpeg did not consume the full motion track.");
            }
        }
    }

    private static string Resize(Track video, int width, int height, bool gpu, bool cpuOutput, bool eightBit)
    {
        var gpuFormat = eightBit ? "nv12" : "p010le";
        var planar = eightBit ? "yuv420p" : "yuv420p10le";
        var filter = gpu ? $"scale_cuda={width}:{height}:format={gpuFormat}:interp_algo=lanczos"
            : $"scale={width}:{height}:flags=lanczos:in_range={video.Range ?? "auto"}:out_range={video.Range ?? "auto"},format={planar}";
        if (gpu && cpuOutput) filter += $",hwdownload,format={gpuFormat},format={planar}";
        return filter + ",setsar=1";
    }

    private Task<string> ProbeJson(string path, CancellationToken token, params string[] args) =>
        MediaTool.RunAsync(ffprobe, ["-v", "error", .. args, "-of", "json", path], token);
    private async Task<MediaInfo> Probe(string path, CancellationToken token) =>
        MediaInfo.Parse(await ProbeJson(path, token, "-show_streams", "-show_format", "-show_chapters"));

    private async Task<bool> HaveNvenc(CancellationToken token)
    {
        if (nvenc.HasValue) return nvenc.Value;
        try
        {
            await MediaTool.RunAsync(ffmpeg, [.. BaseArgs, "-f", "lavfi", "-i", "color=size=128x128:rate=30", "-frames:v", "1",
                "-c:v", "hevc_nvenc", "-profile:v", "main10", "-highbitdepth", "1", "-f", "null", "NUL"], token);
            nvenc = true;
        }
        catch (MediaToolException) { nvenc = false; }
        return nvenc.Value;
    }

    private static bool IsHardwareFailure(string text) => new[] { "cuda", "nvenc", "nvcuda", "device setup", "out of memory", "hardware device" }
        .Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private async Task RunProgress(IEnumerable<string> args, string work, string log, string stage, double start, double span,
        double length, IProgress<MediaProgress> progress, CancellationToken token, bool hasBase = false)
    {
        progress.Report(new(start, stage));
        await MediaTool.RunAsync(ffmpeg, [.. (hasBase ? Array.Empty<string>() : BaseArgs), "-nostats", "-stats_period", "0.5",
            "-progress", "pipe:1", .. args], token, work, line =>
            {
                if (length > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out var us))
                    progress.Report(new(start + span * Math.Clamp(us / (length * 1_000_000), 0, 1), stage));
            }, log);
    }

    private async Task<string?> Verify(MediaInfo source, string partial, int width, int height, Track[] audio, Track[] titles,
        Track[] telemetry, Track? timecode, string input, CancellationToken token)
    {
        var output = await Probe(partial, token);
        Check(output.Video.Width == width && output.Video.Height == height && output.Video.Rotation == 0 && output.Video.Codec == "hevc"
            && output.Video.Format == "yuv420p10le", "Output dimensions, orientation, or codec did not match the preset.");
        Check(source.Chapters == output.Chapters, "Chapter count changed.");
        Check(source.Video.Frames is null || output.Video.Frames is null || source.Video.Frames == output.Video.Frames, "Video frame count changed.");
        if (source.Video.Range is { } range) Check(output.Video.Range == range, "Video color range changed.");
        Check(source.Video.Space is null || source.Video.Space == output.Video.Space, "Video color matrix changed.");
        Check(source.Video.Transfer is null || source.Video.Transfer == output.Video.Transfer, "Video transfer characteristic changed.");
        Check(source.Video.Primaries is null || source.Video.Primaries == output.Video.Primaries, "Video color primaries changed.");
        var tolerance = Math.Max(source.Video.Clock.Seconds(1), output.Video.Clock.Seconds(1)) + 0.000001;
        if (source.Video.Duration is { } len && output.Video.Duration is { } newLen)
            Check(Math.Abs(source.Video.Clock.Seconds(len) - output.Video.Clock.Seconds(newLen)) <= tolerance, "Video duration changed.");
        var before = await Times(input, source.Video, token);
        var after = await Times(partial, output.Video, token);
        Check(before.Length == after.Length, "Video packet count changed.");
        if (before.Length > 0)
        {
            var offset = after[0] - before[0];
            for (var i = 0; i < before.Length; i++)
                Check(Math.Abs(after[i] - before[i] - offset) <= tolerance, $"Video timing changed at frame {i + 1:N0}.");
        }
        string? note = null;
        foreach (var key in new[] { "creation_time", "com.apple.quicktime.creationdate", "com.apple.quicktime.location.ISO6709", "firmware" })
            if (source.Tags.TryGetValue(key, out var value) && (!output.Tags.TryGetValue(key, out var copy) || copy != value)) note = "some source metadata changed";
        if (timecode?.Timecode is { } tc)
            Check(output.Tracks.Any(t => t.Tag == "tmcd" && t.Timecode == tc), "Camera timecode was not preserved.");
        var dstAudio = output.Tracks.Where(t => t.Type == "audio").ToArray();
        var dstTitles = output.Tracks.Where(t => t.Type == "subtitle").ToArray();
        var dstTelemetry = output.Tracks.Where(t => t.Tag == "gpmd").ToArray();
        Check(audio.Length == dstAudio.Length && titles.Length == dstTitles.Length && telemetry.Length == dstTelemetry.Length, "A copied track is missing.");
        for (var i = 0; i < audio.Length; i++)
        {
            var (a, b) = (audio[i], dstAudio[i]);
            Check(a.Codec == b.Codec && a.SampleRate == b.SampleRate && a.Channels == b.Channels, "Audio codec or channel layout changed.");
            var audioStart = Time(a.Clock, a.Start);
            var outputStart = Time(b.Clock, b.Start);
            var videoOffset = (Time(output.Video.Clock, output.Video.Start) ?? 0) - (Time(source.Video.Clock, source.Video.Start) ?? 0);
            if (audioStart is { } start && outputStart is { } shifted)
            {
                var delta = Math.Abs(shifted - start - videoOffset);
                Check(delta < 0.025, "Audio sync changed.");
                if (delta > 0.001) note ??= "audio start timing changed slightly";
            }
            if (Time(a.Clock, a.Duration) is { } duration && Time(b.Clock, b.Duration) is { } copyDuration)
            {
                Check(Math.Abs(duration - copyDuration) < 0.025, "Audio duration changed.");
                if (Math.Abs(duration - copyDuration) > 0.001) note = "audio edit-list timing changed slightly";
            }
        }
        var inTracks = audio.Concat(titles).Concat(telemetry).ToArray();
        if (inTracks.Length != 0)
        {
            var sourceHash = await TrackHash(input, inTracks, token);
            var targetHash = await TrackHash(partial, dstAudio.Concat(dstTitles).Concat(dstTelemetry), token);
            Check(sourceHash == targetHash, "Audio, subtitle or GoPro telemetry payload verification failed.");
        }
        for (var i = 0; i < telemetry.Length; i++)
        {
            var src = await Times(input, telemetry[i], token);
            var dst = await Times(partial, dstTelemetry[i], token);
            Check(src.SequenceEqual(dst), "GoPro telemetry packet timestamps changed.");
        }
        return note;
    }

    private async Task<double[]> Times(string path, Track track, CancellationToken token)
    {
        var text = await MediaTool.RunAsync(ffprobe, ["-v", "error", "-select_streams", $"{track.Index}", "-show_packets",
            "-show_entries", "packet=pts_time", "-of", "csv=p=0", path], token);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => double.TryParse(line.Split(',')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (double?)n : null)
            .Where(n => n.HasValue).Select(n => n!.Value).Order().ToArray();
    }

    private Task<string> TrackHash(string file, IEnumerable<Track> tracks, CancellationToken token) => MediaTool.RunAsync(ffmpeg,
        [.. BaseArgs, "-i", file, .. tracks.SelectMany(t => new[] { "-map", $"0:{t.Index}" }), "-c", "copy", "-f", "streamhash", "-hash", "sha256", "-"], token);

    private async Task VerifyDecode(string file, MediaInfo source, IProgress<MediaProgress> progress, CancellationToken token)
    {
        int frames = 0;
        var gpu = nvenc == true;
        try { await Decode(gpu); }
        catch (MediaToolException ex) when (gpu && IsHardwareFailure(ex.Message)) { frames = 0; await Decode(false); }
        Check(frames > 0 && (source.Video.Frames is null || frames == source.Video.Frames), "Not all video frames decoded during verification.");

        Task<string> Decode(bool hw) => MediaTool.RunAsync(ffmpeg,
            [.. BaseArgs, "-nostats", "-stats_period", "1", "-progress", "pipe:1", .. (hw ? Cuda : []), "-i", file,
             "-map", "0:v:0", "-an", "-fps_mode", "passthrough", "-enc_time_base", "demux", "-f", "null", "NUL"], token,
             progress: line =>
             {
                 if (!line.StartsWith("frame=", StringComparison.Ordinal) || !int.TryParse(line.AsSpan(6), out frames)) return;
                 progress.Report(new(source.Video.Frames is > 0 ? 93 + 6 * Math.Min(1, (double)frames / source.Video.Frames.Value) : 96, "Decoding output for verification"));
             });
    }

    private static double? Time(MediaClock clock, long? value) => clock.Valid && value.HasValue ? clock.Seconds(value.Value) : null;
    private static void Check(bool ok, string error) { if (!ok) throw new InvalidDataException(error); }
    private static void DeletePartial(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
