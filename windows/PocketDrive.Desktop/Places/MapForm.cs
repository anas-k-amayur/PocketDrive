using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PocketDrive.Desktop.Places;

internal sealed class MapForm : Window
{
    private readonly StackPanel fields = new();
    private readonly WrapPanel actions = new();
    internal MapForm(Window owner, string title)
    {
        Owner = owner;
        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Min(SystemParameters.WorkArea.Height - 30, 720);
        Background = Brushes.White;
        var root = new DockPanel { Margin = new Thickness(18) };
        actions.Margin = new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    internal T Add<T>(T control) where T : FrameworkElement
    {
        control.Margin = new Thickness(0, 4, 6, 3);
        fields.Children.Add(control);
        return control;
    }

    internal void Label(string text) => Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });

    internal TextBox Input(string title, string? value = null)
    {
        Label(title);
        return Add(new TextBox { Text = value ?? "", MaxLength = 120 });
    }

    internal CheckBox Check(string title, bool value) => Add(new CheckBox { Content = title, IsChecked = value });

    internal ComboBox Choice(string title, IEnumerable<string> choices, int index = 0)
    {
        Label(title);
        var box = Add(new ComboBox { ItemsSource = choices.ToArray() });
        box.SelectedIndex = Math.Max(0, index);
        return box;
    }

    internal void Button(string text, Action click)
    {
        var button = Add(new Button { Content = text });
        button.Click += (_, _) => click();
    }

    internal bool Confirm(string label = "Apply")
    {
        var button = new Button { Content = label, IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        actions.Children.Add(button);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true });
        button.Click += (_, _) => DialogResult = true;
        return ShowDialog() == true;
    }
}
