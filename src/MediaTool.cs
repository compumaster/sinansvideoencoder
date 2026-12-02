using System.Diagnostics;
using System.IO;
using System.Text;

namespace SinansVideoEncoder;

internal sealed class MediaToolException(string message) : IOException(message);

internal static class MediaTool
{
    public static async Task<string> RunAsync(string executable, IEnumerable<string> args, CancellationToken token,
        string? cwd = null, Action<string>? progress = null, string? logPath = null)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (cwd is not null) start.WorkingDirectory = cwd;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {Path.GetFileName(executable)}.");
        using var cancel = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var output = progress is null ? process.StandardOutput.ReadToEndAsync() : WatchOutput(process.StandardOutput, progress);
        var errors = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, errors, process.WaitForExitAsync());
        var stderr = await errors;
        if (logPath is not null && stderr.Length != 0) await File.AppendAllTextAsync(logPath, stderr + Environment.NewLine);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var clean = stderr.Trim();
            if (clean.Length > 2400) clean = clean[^2400..];
            throw new MediaToolException(clean.Length > 0 ? clean : $"{Path.GetFileName(executable)} exited with code {process.ExitCode}.");
        }
        return await output;
    }

    private static async Task<string> WatchOutput(StreamReader reader, Action<string> consumer)
    {
        while (await reader.ReadLineAsync() is { } line) consumer(line);
        return "";
    }
}
