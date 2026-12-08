using System.Windows;
using System.Windows.Controls;

namespace Sforge.UiTestApp;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    /// <summary>Updates the greeting after a short delay, so tests must wait for asynchronous UI updates.</summary>
    private async void OnGreet(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text;
        await Task.Delay(300);
        var color = (ColorBox.SelectedItem as ComboBoxItem)?.Content ?? "no color";
        GreetingText.Text = $"Hello, {name} ({color})";
    }
}
