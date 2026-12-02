using System.IO;
using System.Windows;

namespace SinansVideoEncoder;

internal static class App
{
    [STAThread]
    public static int Main()
    {
        try
        {
            var data = Path.Combine(AppContext.BaseDirectory, "data");
            Directory.CreateDirectory(data);
            using var instance = new FileStream(Path.Combine(data, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            return app.Run(new MainWindow(data));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Cannot open the encoder. Check that the folder is writable and the app isn't already open.\n\n{ex.Message}",
                "Sinan’s Video Encoder", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
