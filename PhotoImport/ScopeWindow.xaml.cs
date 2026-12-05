using System.Windows;

namespace PhotoImport;

public partial class ScopeWindow : DialogWindow
{
    public bool IncludeHidden { get; private set; }

    public ScopeWindow(int shown, int total)
    {
        InitializeComponent();
        Explanation.Text = $"共勾選 {total:N0} 個檔案，其中 {total - shown:N0} 個因日期或類型篩選而未顯示。";
        ShownOnly.Content = $"只匯入目前顯示且已勾選的檔案（{shown:N0} 個）";
        ShownOnly.IsEnabled = shown > 0;
        AllChecked.Content = $"匯入所有已勾選的檔案（{total:N0} 個）";
        Loaded += (_, _) => { if (shown == 0) CancelScope.Focus(); else ShownOnly.Focus(); };
    }

    void ChooseShown(object sender, RoutedEventArgs e) => DialogResult = true;
    void ChooseAll(object sender, RoutedEventArgs e)
    {
        IncludeHidden = true;
        DialogResult = true;
    }
}
