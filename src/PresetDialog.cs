using System.Windows;
using System.Windows.Controls;

namespace SinansVideoEncoder;

internal sealed class PresetDialog : Window
{
    private static readonly int[] Heights = [2160, 1440, 1080, 720];
    private readonly TextBox name;
    private readonly ComboBox resolution, quality;
    private readonly CheckBox stabilize;
    public Preset? Result { get; private set; }
    public bool RemoveRequested { get; private set; }

    public PresetDialog(Window owner, Preset? preset)
    {
        Owner = owner;
        Title = preset is null ? "Add preset" : "Edit preset";
        Width = 370;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new(20) };
        Content = body;
        name = new TextBox { Text = preset?.Name ?? "", MaxLength = 60 };
        resolution = new ComboBox { ItemsSource = Heights.Select(Preset.Resolution).ToArray(), SelectedIndex = Array.IndexOf(Heights, preset?.Height ?? 1440) };
        quality = new ComboBox { ItemsSource = Enum.GetValues<PictureQuality>().Select(Preset.QualityLabel).ToArray(), SelectedIndex = (int)(preset?.Quality ?? PictureQuality.MediumHigh) };
        stabilize = new CheckBox { Content = "Reduce camera shake (two passes)", IsChecked = preset?.Stabilize ?? false, Margin = new(0, 12, 0, 0) };
        Add("Preset name", name);
        Add("Resolution", resolution);
        Add("Quality", quality);
        body.Children.Add(stabilize);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 18, 0, 0) };
        body.Children.Add(buttons);
        if (preset is not null)
        {
            var remove = Button("Remove", buttons);
            remove.Click += (_, _) => { RemoveRequested = true; DialogResult = true; };
        }
        Button("Cancel", buttons).IsCancel = true;
        var save = Button("Save", buttons);
        save.IsDefault = true;
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) { name.Focus(); return; }
            Result = new(name.Text.Trim(), Heights[resolution.SelectedIndex], (PictureQuality)quality.SelectedIndex, stabilize.IsChecked == true);
            DialogResult = true;
        };
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };

        void Add(string label, Control target)
        {
            body.Children.Add(new Label { Content = label, Target = target, Padding = new(0, 8, 0, 3) });
            body.Children.Add(target);
        }
    }

    private static Button Button(string label, Panel panel)
    {
        var button = new Button { Content = label, Padding = new(12, 5, 12, 5), Margin = new(6, 0, 0, 0) };
        panel.Children.Add(button);
        return button;
    }
}
