using System.Windows;
using System.Windows.Controls;

namespace StarCitizen.Crewmate.Agent;

internal static class DevicePicker
{
    private static readonly string Preference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScCrewmate", "vjoy-device.txt");

    internal static int? Saved() => File.Exists(Preference) && int.TryParse(File.ReadAllText(Preference), out int id)
        && id is >= 1 and <= 16 ? id : null;

    internal static void Remember(int id)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
        File.WriteAllText(Preference, id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static int? Choose(uint? current = null, Window? owner = null, string? reason = null)
    {
        var window = new Window
        {
            Title = "Choose a vJoy device · Star Citizen Crewmate", Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        window.Content = panel;
        panel.Children.Add(new TextBlock { Text = "Choose a vJoy device", FontSize = 22, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "In Configure vJoy, set up a number dedicated to Star Citizen Crewmate. The default mapping needs X, Y and at least one button. Select the same number here.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 12) });
        if (reason is not null) panel.Children.Add(new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12), Foreground = System.Windows.Media.Brushes.DarkRed });
        var device = new ComboBox { ItemsSource = Enumerable.Range(1, 16), SelectedItem = (int?)current, MinHeight = 30 };
        System.Windows.Automation.AutomationProperties.SetName(device, "vJoy device number");
        panel.Children.Add(device);
        var connect = new Button { Content = "Use this device", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 16, 0, 0), IsEnabled = device.SelectedItem is int };
        device.SelectionChanged += (_, _) => connect.IsEnabled = device.SelectedItem is int;
        connect.Click += (_, _) => window.DialogResult = true;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = connect.Padding, Margin = new Thickness(0, 16, 8, 0) });
        actions.Children.Add(connect);
        panel.Children.Add(actions);
        return window.ShowDialog() == true ? (int?)device.SelectedItem : null;
    }
}
