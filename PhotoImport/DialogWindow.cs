using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace PhotoImport;

public class DialogWindow : Window
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    public DialogWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontSize = 14;
        UseLayoutRounding = true;
        SourceInitialized += (_, _) =>
        {
            int rounded = 2;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref rounded, sizeof(int));
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
    }

    public bool? Present(MainWindow parent)
    {
        Owner = parent;
        parent.Dimming.Visibility = Visibility.Visible;
        try { return ShowDialog(); }
        finally { parent.Dimming.Visibility = Visibility.Collapsed; }
    }

    public static DialogWindow Create(string heading, FrameworkElement body, double width, double? height = null)
    {
        var dialog = new DialogWindow { Title = heading, Width = width };
        if (height.HasValue) dialog.Height = height.Value;
        else dialog.SizeToContent = SizeToContent.Height;
        var layout = new DockPanel();
        var title = new TextBlock
        {
            Text = heading, FontSize = 20, FontWeight = FontWeights.SemiBold,
            Margin = new(24, 20, 24, 12), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = heading
        };
        DockPanel.SetDock(title, Dock.Top);
        layout.Children.Add(title);
        var close = new Button { Content = "關閉", IsCancel = true, MinWidth = 106, Padding = new(16, 6, 16, 6), HorizontalAlignment = HorizontalAlignment.Right };
        close.SetResourceReference(StyleProperty, "AccentButtonStyle");
        var footer = new Border
        {
            Padding = new(24, 15, 24, 15), Background = new SolidColorBrush(Color.FromArgb(18,128,128,128)),
            BorderThickness = new(0, 1, 0, 0), BorderBrush = new SolidColorBrush(Color.FromArgb(42,128,128,128)), Child = close
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        body.Margin = new(24, 0, 24, 20);
        layout.Children.Add(body);
        dialog.Content = layout;
        return dialog;
    }
}
