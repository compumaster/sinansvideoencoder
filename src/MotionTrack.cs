using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SinansVideoEncoder;

internal static partial class MotionTrack
{
    [GeneratedRegex(@"\(LM (-?\d+) (-?\d+) (\d+) (\d+) (\d+) ")]
    private static partial Regex Fields();
    [GeneratedRegex(@"^Frame (\d+) \(List (\d+) \[")]
    private static partial Regex Frame();

    public static int Prepare(string input, string output, int scale, CancellationToken token)
    {
        using var reader = File.OpenText(input);
        using var writer = new StreamWriter(output, false, new UTF8Encoding(false)) { NewLine = "\n" };
        if (reader.ReadLine() != "VID.STAB 1") throw new InvalidDataException("Unsupported stabilization data.");
        writer.WriteLine("VID.STAB 1");
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.StartsWith('#')) { writer.WriteLine(line); continue; }
            var frame = Frame().Match(line);
            if (!frame.Success || Read(frame.Groups[1].ValueSpan) != ++count || !line.EndsWith("])"))
                throw new InvalidDataException("Incomplete stabilization frame data.");
            var fields = 0;
            var row = Fields().Replace(line, match =>
            {
                fields++;
                if (scale == 1) return match.Value;
                return FormattableString.Invariant($"(LM {Scaled(1)} {Scaled(2)} {Scaled(3)} {Scaled(4)} {Scaled(5)} ");
                int Scaled(int i) => Read(match.Groups[i].ValueSpan) * scale;
            });
            if (Read(frame.Groups[2].ValueSpan) != fields) throw new InvalidDataException("Incomplete stabilization motion fields.");
            writer.WriteLine(row);
        }
        if (count == 0) throw new InvalidDataException("No stabilization frames found.");
        return count;
    }

    private static int Read(ReadOnlySpan<char> data) => int.Parse(data, CultureInfo.InvariantCulture);
}
