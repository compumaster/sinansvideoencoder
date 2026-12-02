using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace SinansVideoEncoder;

public partial class MainWindow : Window
{
    public ObservableCollection<Preset> Presets { get; }
    public ObservableCollection<Job> Jobs { get; }
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mov", ".mp4", ".m4v", ".mkv", ".avi", ".mts", ".m2ts", ".webm", ".mpg", ".mpeg", ".wmv", ".3gp", ".ts" };
    private readonly string stateFile;
    private readonly MediaEngine engine;
    private Job? active;
    private CancellationTokenSource? activeCancellation;
    private Task? worker;
    private bool paused, closing, allowClose, storageFailed;

    public MainWindow(string data)
    {
        stateFile = Path.Combine(data, "queue.json");
        var state = AppState.Load(stateFile);
        Presets = new(state.Presets);
        Jobs = new(state.Jobs);
        paused = state.Paused;
        foreach (var job in Jobs.Where(j => j.Status == JobStatus.Running))
        {
            job.Status = JobStatus.Queued;
            job.Progress = 0;
            job.Detail = "Queued after restart";
        }
        engine = new(AppContext.BaseDirectory, data);
        InitializeComponent();
        DataContext = this;
        RefreshStatus();
        Loaded += (_, _) => StartWorker();
        Closing += CloseWindow;
    }

    private bool Save()
    {
        try
        {
            new AppState([.. Presets], [.. Jobs], paused).Save(stateFile);
            storageFailed = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            storageFailed = true;
            paused = true;
            StatusText.Text = $"Queue could not be saved: {ex.Message}";
            PauseButton.Content = "Resume queue";
            return false;
        }
    }

    private void RefreshStatus(string? message = null)
    {
        if (storageFailed) return;
        PauseButton.Content = paused ? "Resume queue" : "Pause after current";
        var queued = Jobs.Count(job => job.Status == JobStatus.Queued);
        StatusText.Text = message ?? (paused ? $"Paused · {queued} waiting" : active is null
            ? $"Ready · {queued} waiting" : $"Processing {active.FileName} · {queued} waiting");
    }

    private void StartWorker()
    {
        if (closing || paused || storageFailed || worker is { IsCompleted: false }) return;
        worker = RunQueue();
    }

    private async Task RunQueue()
    {
        while (!closing && !paused && !storageFailed && Jobs.FirstOrDefault(job => job.Status == JobStatus.Queued) is { } job)
        {
            using var cancel = new CancellationTokenSource();
            active = job;
            activeCancellation = cancel;
            job.Status = JobStatus.Running;
            job.Detail = "Opening source";
            if (!Save())
            {
                job.Status = JobStatus.Queued;
                active = null;
                activeCancellation = null;
                return;
            }
            RefreshStatus();
            var progress = new Progress<MediaProgress>(update =>
            {
                if (active != job || job.Status != JobStatus.Running) return;
                job.Progress = update.Percent;
                job.Detail = update.Stage;
            });
            try
            {
                var result = await Task.Run(() => engine.EncodeAsync(job, progress, cancel.Token));
                job.Output = result.Output;
                job.Detail = result.Note is null ? "Verified • original kept" : $"Verified • {result.Note}";
                job.Progress = 100;
                job.Status = JobStatus.Complete;
                if (Save() && !closing && !cancel.IsCancellationRequested && DeleteOriginal.IsChecked == true)
                {
                    if (result.Note is not null)
                        job.Detail += " • original kept";
                    else if (Jobs.Any(other => other != job && other.Status is JobStatus.Queued or JobStatus.Failed &&
                                          StringComparer.OrdinalIgnoreCase.Equals(other.Source, job.Source)))
                        job.Detail = "Verified • original kept for another queued or failed job";
                    else
                    {
                        try
                        {
                            result.RemoveOriginal(job.Source);
                            job.Detail = "Verified • original deleted";
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { job.Detail = $"Verified • original kept: {ex.Message}"; }
                    }
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                job.Status = closing ? JobStatus.Queued : JobStatus.Cancelled;
                job.Progress = 0;
                job.Detail = closing ? "Queued after restart" : "Cancelled • original kept";
            }
            catch (Exception ex)
            {
                job.Status = JobStatus.Failed;
                job.Detail = ex.Message;
            }
            finally
            {
                active = null;
                activeCancellation = null;
                Save();
                RefreshStatus();
            }
        }
    }

    private void Queue(IEnumerable<string> files, Preset preset)
    {
        var added = 0;
        foreach (var file in files)
        {
            if (!Extensions.Contains(Path.GetExtension(file)) || !File.Exists(file)) continue;
            var path = Path.GetFullPath(file);
            if (Jobs.Any(job => job.Status is JobStatus.Queued or JobStatus.Running && job.Preset == preset &&
                                StringComparer.OrdinalIgnoreCase.Equals(job.Source, path))) continue;
            Jobs.Add(new() { Source = path, Preset = preset, Detail = "Waiting" });
            added++;
        }
        if (added == 0) { RefreshStatus("No new supported video files were added."); return; }
        if (Save()) { RefreshStatus(); StartWorker(); }
    }

    private void ZoneDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void ZoneDrop(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Preset preset } && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            Queue(files, preset);
        e.Handled = true;
    }

    private void PickFiles(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Preset preset }) return;
        var dialog = new OpenFileDialog { Multiselect = true, Filter = $"Video files|{string.Join(';', Extensions.Select(ext => "*" + ext))}|All files|*.*" };
        if (dialog.ShowDialog(this) == true) Queue(dialog.FileNames, preset);
    }

    private void AddPreset(object sender, RoutedEventArgs e) => ChangePreset(null);
    private void EditPreset(object sender, RoutedEventArgs e) => ChangePreset((Preset)((Button)sender).Tag);
    private void ChangePreset(Preset? preset)
    {
        var dialog = new PresetDialog(this, preset);
        if (dialog.ShowDialog() != true) return;
        var index = preset is null ? -1 : Presets.IndexOf(preset);
        if (dialog.RemoveRequested && index >= 0) Presets.RemoveAt(index);
        else if (dialog.Result is { } result)
        {
            if (index < 0) Presets.Add(result);
            else Presets[index] = result;
        }
        Save();
    }

    private void ToggleDelete(object sender, RoutedEventArgs e)
    {
        if (DeleteOriginal.IsChecked == true && MessageBox.Show(this,
            "Permanently delete eligible source videos after their new copies pass verification? This applies to queued and running jobs while the switch is on. Sources with unpreserved tracks are kept. The switch is off each time the app opens.",
            "Delete original", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            DeleteOriginal.IsChecked = false;
    }

    private void TogglePause(object sender, RoutedEventArgs e)
    {
        paused = !paused;
        if (Save()) { RefreshStatus(); StartWorker(); }
    }

    private void CancelJob(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is not Job job) return;
        if (job == active) { job.Detail = "Cancelling…"; activeCancellation?.Cancel(); }
        else if (job.Status == JobStatus.Queued)
        {
            job.Status = JobStatus.Cancelled;
            job.Detail = "Cancelled • original kept";
            Save();
            RefreshStatus();
        }
    }

    private void RetryJob(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is not Job { Status: JobStatus.Failed or JobStatus.Cancelled } job) return;
        job.Status = JobStatus.Queued;
        job.Progress = 0;
        job.Detail = "Waiting";
        if (Save()) { RefreshStatus(); StartWorker(); }
    }

    private void ClearFinished(object sender, RoutedEventArgs e)
    {
        foreach (var job in Jobs.Where(job => job.Status is JobStatus.Complete or JobStatus.Cancelled).ToArray()) Jobs.Remove(job);
        Save();
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is not Job job) return;
        var file = job.Output ?? job.Source;
        var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        if (File.Exists(file)) start.ArgumentList.Add($"/select,{file}");
        else if (Path.GetDirectoryName(file) is { } folder && Directory.Exists(folder)) start.ArgumentList.Add(folder);
        else return;
        Process.Start(start);
    }

    private async void CloseWindow(object? sender, CancelEventArgs e)
    {
        if (allowClose || worker is not { IsCompleted: false }) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        activeCancellation?.Cancel();
        await worker;
        allowClose = true;
        Close();
    }
}
