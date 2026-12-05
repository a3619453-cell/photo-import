using System.IO;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Diagnostics;
using MediaDevices;
using Microsoft.Win32;
using System.Text.Json;

namespace PhotoImport;

public partial class MainWindow : Window
{
    readonly string Store;
    string Log => Path.Combine(Store, "history.jsonl");
    string Config => Path.Combine(Store, "settings.json");
    record Settings(string Folder, int Layout, bool GroupByFormat = false);
    List<Photo> photos = [], visible = [];
    List<Source> sources = [];
    List<Outcome> outcomes = [];
    MediaDevice? device;
    CancellationTokenSource? work;
    CancellationTokenSource previews = new();
    readonly SemaphoreSlim thumbGate = new(1);
    readonly HashSet<Photo> requested = [];
    readonly HashSet<Photo> unavailableThumbnails = [];
    readonly HashSet<FrameworkElement> realizedTiles = [];
    readonly Queue<Photo> cache = [];
    bool ready, grouping, updating, exit;
    int columns = 4;
    readonly DispatcherTimer deviceTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    bool pendingDiscovery, scanFromWelcome, choosingScope, invalidRange;
    IntPtr DeviceChange(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0219 && wParam.ToInt64() is 7 or 0x8000 or 0x8004)
        {
            deviceTimer.Stop();
            deviceTimer.Start();
        }
        return IntPtr.Zero;
    }
    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoImport")) { }
    public MainWindow(string storage)
    {
        Store = storage;
        InitializeComponent();
        Tag = columns;
        Location.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrEmpty(Location.Text) || Location.Text.Contains(@"\OneDrive", StringComparison.OrdinalIgnoreCase))
            Location.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        try
        {
            if (File.Exists(Config) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(Config)) is { } s)
            {
                Location.Text = s.Folder;
                LayoutMode.SelectedIndex = Math.Clamp(s.Layout, 0, 3);
                GroupByFormat.IsChecked = s.GroupByFormat;
            }
        }
        catch (Exception) { Status.Text = "無法讀取上次的設定，請確認儲存位置。"; }
        ready = true;
        UpdateSettings();
        Gallery.SizeChanged += (_, _) =>
        {
            int n = Math.Max(2, (int)((Gallery.ActualWidth - 18) / 155));
            if (n != columns) { columns = n; Tag = n; Rows(); }
        };
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(DeviceChange);
        deviceTimer.Tick += async (_, _) =>
        {
            deviceTimer.Stop();
            if (work != null || updating || choosingScope) { pendingDiscovery = true; return; }
            await Discover();
        };
        Closed += (_, _) => deviceTimer.Stop();
        Loaded += async (_, _) => await Discover();
        Closing += (_, e) =>
        {
            if (work != null) { e.Cancel = true; exit = true; Cancel(); return; }
            previews.Cancel();
            if (thumbGate.Wait(0)) { try { Disconnect(); } finally { thumbGate.Release(); } }
        };
    }
    void Disconnect() { try { device?.Disconnect(); } catch { } device = null; }
    void Error(Exception e)
    {
        Status.Text = e.Message;
        var message = new TextBlock { Text = e.Message, TextWrapping = TextWrapping.Wrap };
        var scroll = new ScrollViewer { Content = message, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DialogWindow.Create("無法完成操作", scroll, 448).Present(this);
    }
    async Task Discover()
    {
        if (work != null || updating) return;
        updating = true;
        try
        {
            Sources.IsEnabled = false;
            var old = Sources.SelectedIndex > 0 ? Sources.SelectedItem as Source : null;
            var found = await Task.Run(Engine.Devices);
            if (work != null || !updating) return;
            bool disconnected = old?.Id != null && !found.Any(s => s.Id == old.Id);
            if (disconnected)
            {
                Reset();
                old = null;
                if (thumbGate.Wait(0)) { try { Disconnect(); } finally { thumbGate.Release(); } }
            }
            if (old?.Id != null && device != null)
            {
                int index = found.FindIndex(s => s.Id == old.Id);
                if (index >= 0) found[index] = old;
            }
            if (old?.Folder != null && !found.Contains(old) && Directory.Exists(old.Folder)) found.Insert(0, old);
            var cameras = found.Where(s => s.Id != null).ToList();
            var selected = old?.Id != null ? found.FirstOrDefault(s => s.Id == old.Id) : old;
            if (selected != null && !found.Contains(selected)) { Reset(); selected = null; }
            selected ??= cameras.Count == 1 ? cameras[0] : found.Count == 1 ? found[0] : null;
            sources = [new("選擇相機或記憶卡", null), .. found];
            Sources.ItemsSource = sources;
            Sources.SelectedIndex = selected == null ? 0 : sources.IndexOf(selected);
            if (photos.Count == 0)
            {
                ShowSource();
                Status.Text = disconnected ? "裝置已移除，請重新連接。" : found.Count == 0 ? "連接裝置後會自動偵測，也可以選擇資料夾。" : "匯入後會保留來源檔案。";
            }
        }
        catch (Exception e) { Status.Text = "無法搜尋裝置，可改選資料夾。" + e.Message; }
        finally { Sources.IsEnabled = true; updating = false; ScanButton.IsEnabled = Sources.SelectedIndex > 0; ResumeDiscovery(); }
    }
    void ResumeDiscovery()
    {
        if (pendingDiscovery && !exit) { pendingDiscovery = false; deviceTimer.Start(); }
    }
    void ShowSource()
    {
        bool selected = Sources.SelectedIndex > 0;
        EmptyTitle.Text = selected ? ((Source)Sources.SelectedItem).Label : "從哪裡匯入？";
        Hint.Text = selected ? "已連接，準備好掃描相片與影片。" : "連接相機、插入記憶卡，或將資料夾拖到這裡。";
        scanFromWelcome = selected;
        SourceAction.Content = selected ? "掃描相片與影片" : "選擇來源資料夾";
    }
    void PrimarySource(object sender, RoutedEventArgs e)
    {
        if (Sources.SelectedIndex > 0 && scanFromWelcome) _ = Scan();
        else Folder(sender, e);
    }
    async void Refresh(object sender, RoutedEventArgs e) => await Discover();
    void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating) return;
        ScanButton.IsEnabled = Sources.SelectedIndex > 0;
        Reset();
        ShowSource();
    }
    string? Pick(string title, string? location = null)
    {
        var d = new OpenFolderDialog { Title = title, InitialDirectory = location ?? "", Multiselect = false };
        return d.ShowDialog(this) == true ? d.FolderName : null;
    }
    void Folder(object sender, RoutedEventArgs e) { if (Pick("選取相機記憶卡或相片資料夾") is string s) Choose(s); }
    void Dropped(object sender, DragEventArgs e)
    {
        if (work == null && !updating && e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0 && Directory.Exists(paths[0])) Choose(paths[0]);
    }
    void Choose(string path)
    {
        updating = true;
        var src = new Source(path, path);
        sources = [new("選擇相機或記憶卡", null), src, .. sources.Skip(1).Where(s => s.Id != null || (s.Folder != null && Path.GetPathRoot(s.Folder) == s.Folder && s.Folder != path))];
        Sources.ItemsSource = sources; Sources.SelectedIndex = 1; ScanButton.IsEnabled = true;
        updating = false; _ = Scan();
    }
    void Rescan(object sender, RoutedEventArgs e) => _ = Scan();
    void Reset()
    {
        PauseThumbnails();
        ResumeThumbnails();
        cache.Clear();
        unavailableThumbnails.Clear();
        invalidRange = false; photos = []; visible = []; Rows(); Tools.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible; EmptyTitle.Text = "從哪裡匯入？"; Hint.Text = "連接相機、插入記憶卡，或將資料夾拖到這裡。";
        scanFromWelcome = false;
        SourceAction.Content = "選擇來源資料夾";
        Details.Visibility = Visibility.Collapsed; Count();
    }
    CancellationToken Begin(string text)
    {
        work = new(); Workspace.IsEnabled = false; Start.IsEnabled = true; Start.Content = "取消";
        Progress.Visibility = Visibility.Visible; Progress.IsIndeterminate = true; Progress.Value = 0;
        Status.Text = text; return work.Token;
    }
    void End()
    {
        work?.Dispose(); work = null; Workspace.IsEnabled = true; Start.Content = "開始匯入"; Progress.Visibility = Visibility.Collapsed;
        Count(); UpdateSettings(); ResumeDiscovery(); if (exit) Close();
    }
    void Cancel() { work?.Cancel(); Status.Text = "正在取消，請稍候…"; Start.IsEnabled = false; }
    async Task Scan()
    {
        if (work != null || Sources.SelectedItem is not Source src || Sources.SelectedIndex <= 0) return;
        Reset(); var token = Begin("正在掃描相片與影片…");
        EmptyTitle.Text = "正在掃描…"; Hint.Text = "正在讀取檔案資訊";
        try
        {
            await thumbGate.WaitAsync(token);
            try
            {
                photos = await Task.Run(() =>
                {
                    Disconnect();
                    if (src.Id != null) device = Engine.Connect(src.Id);
                    var list = new List<Photo>();
                    foreach (var p in Engine.Scan(src, device, token))
                    {
                        list.Add(p);
                        if (list.Count % 50 == 0) { int n = list.Count; Dispatcher.InvokeAsync(() => Status.Text = $"已找到 {n:N0} 個檔案…"); }
                    }
                    return list.OrderByDescending(p => p.Date).ThenBy(p => p.Name).ToList();
                }, token);
            }
            finally { thumbGate.Release(); }
            if (device != null)
            {
                try
                {
                    var label = Engine.DeviceLabel(device.FriendlyName, device.Description, device.Model, device.Manufacturer);
                    if (label != src.Label && label != "可攜式裝置")
                    {
                        updating = true;
                        int index = Sources.SelectedIndex;
                        sources[index] = src with { Label = label };
                        Sources.Items.Refresh();
                        Sources.SelectedIndex = index;
                    }
                }
                catch (Exception) { /* Some drivers expose only the discovery name. */ }
                finally { updating = false; }
            }
            foreach (var p in photos) p.PropertyChanged += (_, e) => { if (!grouping && e.PropertyName == nameof(Photo.Selected)) Count(); };
            updating = true; Filter.SelectedIndex = 0;
            FromDate.SelectedDate = photos.LastOrDefault()?.Date.Date;
            ToDate.SelectedDate = photos.FirstOrDefault()?.Date.Date;
            RangePanel.Visibility = Visibility.Collapsed;
            Dates.ItemsSource = new[] { "所有日期", "日期區間" }.Concat(photos.Select(x => x.Date.ToString("yyyy/MM/dd")).Distinct()).ToList();
            Dates.SelectedIndex = 0; updating = false;
            Tools.Visibility = photos.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplyFilter();
            Status.Text = photos.Count == 0 ? "請確認裝置已解鎖，或選擇其他資料夾。" : "在「所有日期」選擇日期區間。全選與取消全選只影響目前顯示的檔案。";
        }
        catch (OperationCanceledException) { Reset(); ShowSource(); Status.Text = "已取消掃描。"; }
        catch (Exception e) { Reset(); ShowSource(); Error(e); }
        finally { End(); }
    }
    void FilterChanged(object sender, SelectionChangedEventArgs e) { if (ready && !updating) ApplyFilter(); }
    void ClearRange(object sender, RoutedEventArgs e)
    {
        updating = true;
        FromDate.SelectedDate = photos.LastOrDefault()?.Date.Date;
        ToDate.SelectedDate = photos.FirstOrDefault()?.Date.Date;
        updating = false;
        Dates.SelectedIndex = 0;
    }
    void ApplyFilter()
    {
        bool range = Dates.SelectedIndex == 1;
        RangePanel.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
        DateTime? first = FromDate.SelectedDate?.Date, last = ToDate.SelectedDate?.Date;
        invalidRange = range && (first == null || last == null || first > last);
        bool IncludeDate(Photo p) => range ? !invalidRange && p.Date.Date >= first && p.Date.Date <= last
            : Dates.SelectedIndex <= 0 || p.Date.ToString("yyyy/MM/dd") == Dates.SelectedItem as string;
        visible = photos.Where(p => (Filter.SelectedIndex switch { 1 => p.Kind == "相片", 2 => p.Kind == "RAW", 3 => p.Kind == "影片", 4 => p.Result == "失敗", _ => true }) &&
            IncludeDate(p)).ToList();
        RangeInfo.Text = invalidRange ? (first == null || last == null ? "請選擇開始和結束日期。" : "結束日期必須與開始日期相同或更晚。")
            : $"包含起訖當天，共 {visible.Count:N0} 個檔案";
        Empty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = photos.Count == 0 ? "找不到相片或影片" : "沒有符合條件的檔案";
        Hint.Text = photos.Count == 0 ? "請檢查來源或選擇其他資料夾。" : "試試其他日期或檔案類型。";
        if (invalidRange) Empty.Visibility = Visibility.Collapsed;
        Rows(); Count();
    }
    readonly List<DayHeader> days = [];
    void Rows()
    {
        var rows = new List<object>();
        days.Clear();
        foreach (var group in visible.GroupBy(p => p.Date.Date).OrderByDescending(g => g.Key))
        {
            var header = new DayHeader(group.Key, group.ToArray());
            days.Add(header);
            rows.Add(header);
            foreach (var chunk in header.Files.Chunk(columns)) rows.Add(new PhotoRow(chunk));
        }
        Gallery.ItemsSource = rows;
    }
    void SelectDay(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DayHeader day }) return;
        bool value = !day.Files.All(p => p.Selected);
        grouping = true;
        foreach (var p in day.Files) p.Selected = value;
        grouping = false;
        Count();
    }
    void Count()
    {
        foreach (var day in days) day.Refresh();
        int n = 0; long size = 0;
        foreach (var p in photos) if (p.Selected) { n++; size += p.Size; }
        int hidden = n - visible.Count(p => p.Selected);
        Summary.Text = photos.Count == 0 ? "尚未選取檔案" : $"已選 {n:N0} / {photos.Count:N0} 個檔案　{Engine.Bytes(size)}";
        if (hidden > 0) Summary.Text = $"目前顯示的檔案中已選 {n-hidden:N0} 個，另有 {hidden:N0} 個已勾選但未顯示";
        if (work == null) Start.IsEnabled = n > 0 && !invalidRange;
    }
    void SetAll(bool value) { grouping = true; foreach (var p in visible) p.Selected = value; grouping = false; Count(); }
    void All(object sender, RoutedEventArgs e) => SetAll(true);
    void None(object sender, RoutedEventArgs e) => SetAll(false);
    void Toggle(object sender, MouseButtonEventArgs e)
    {
        if (sender is Grid { DataContext: Photo p } g && !g.Children.OfType<Border>().Any(b => b.Child is CheckBox && b.IsMouseOver)) p.Selected = !p.Selected;
    }
    void PauseThumbnails()
    {
        previews.Cancel();
        requested.Clear();
    }
    void ResumeThumbnails()
    {
        previews.Dispose();
        previews = new();
    }
    void TileLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement tile && realizedTiles.Add(tile))
            _ = LoadThumbnail(tile);
    }
    void TileUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement tile) realizedTiles.Remove(tile);
    }
    void TileChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement tile && realizedTiles.Contains(tile)) _ = LoadThumbnail(tile);
    }
    async Task LoadThumbnail(FrameworkElement tile)
    {
        if (previews.IsCancellationRequested || tile.DataContext is not Photo p || p.Thumb != null ||
            (p.Kind == "影片" && !p.OnDevice) || unavailableThumbnails.Contains(p) || !requested.Add(p)) return;
        var token = previews.Token;
        try
        {
            await thumbGate.WaitAsync(token);
            try
            {
                if (!realizedTiles.Contains(tile) || tile.DataContext != p) return;
                var thumb = await Task.Run(() => Preview.Load(p, false, token), token);
                token.ThrowIfCancellationRequested();
                p.Thumb = thumb; cache.Enqueue(p);
                if (cache.Count > 180) cache.Dequeue().Thumb = null;
            }
            finally { thumbGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) unavailableThumbnails.Add(p);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                requested.Remove(p);
                // A recycled tile for this photo may have appeared while the request was queued.
                if (p.Thumb == null && !unavailableThumbnails.Contains(p))
                {
                    var activeTile = realizedTiles.FirstOrDefault(element => element.DataContext == p);
                    if (activeTile != null) _ = LoadThumbnail(activeTile);
                }
            }
        }
    }
    void PreviewPhoto(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Photo p }) return;
        var image = new Image { Stretch = System.Windows.Media.Stretch.Uniform, Source = p.Thumb, Margin = new(14) };
        var label = new TextBlock { Text = p.Date.ToString("yyyy/MM/dd ") + p.Caption + "　　正在讀取預覽…", Margin = new(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        var panel = new DockPanel(); DockPanel.SetDock(label, Dock.Bottom); panel.Children.Add(label); panel.Children.Add(image);
        var popup = DialogWindow.Create(p.Name, panel, ActualWidth * .90, ActualHeight * .92);
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        popup.Closed += (_, _) => cts.Cancel();
        popup.Loaded += async (_, _) =>
        {
            try
            {
                await thumbGate.WaitAsync(token);
                try
                {
                    image.Source = await Task.Run(() => Preview.Load(p, true, token), token);
                    label.Text = p.Date.ToString("yyyy/MM/dd ") + p.Caption + "　　" + p.PathName;
                }
                finally { thumbGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { label.Text = "無法顯示大圖，仍可匯入原始檔案。"; }
        };
        PauseThumbnails();
        try { popup.Present(this); }
        finally
        {
            ResumeThumbnails();
            foreach (var tile in realizedTiles) _ = LoadThumbnail(tile);
        }
    }
    void Target(object sender, RoutedEventArgs e)
    {
        if (Pick("選擇儲存位置或新增資料夾", Location.Text) is not string folder) return;
        try { SetTargetFolder(folder); }
        catch (Exception ex) { Error(ex); }
    }
    void SetTargetFolder(string folder)
    {
        Location.Text = folder;
        UpdateSettings();
        SavePreferences();
    }
    void SavePreferences()
    {
        Directory.CreateDirectory(Store);
        var settings = new Settings(Location.Text, LayoutMode.SelectedIndex, GroupByFormat.IsChecked == true);
        File.WriteAllText(Config, JsonSerializer.Serialize(settings));
    }
    string Root() => Engine.Destination(Location.Text, Sub.Text);
    void Open(object sender, RoutedEventArgs e)
    {
        try
        {
            var target = Root();
            if (!Directory.Exists(target)) target = Location.Text;
            if (!Directory.Exists(target)) throw new IOException("資料夾尚未建立。請變更位置或完成首次匯入。");
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) { Error(ex); }
    }
    void SettingsChanged(object sender, RoutedEventArgs e) { if (ready) UpdateSettings(); }
    void UpdateSettings()
    {
        int layout = LayoutMode.SelectedIndex;
        Example.Text = layout switch
        {
            1 or 2 => "讀不到拍攝日期時，會使用檔案日期。",
            3 => $"今天會存入 {DateTime.Today:yyyy-MM-dd}。",
            _ => ""
        };
        Example.Visibility = Example.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FormatExample.Text = layout > 0
            ? "在各日期資料夾下建立 RAF、DNG、JPEG 等子資料夾。"
            : "在匯入位置下直接建立 RAF、DNG、JPEG 等子資料夾。";
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Root())!);
            Space.Text = $"可用空間　{Engine.Bytes(drive.AvailableFreeSpace)}";
        }
        catch { Space.Text = "無法取得可用空間，請確認路徑。"; }
    }
    async void Run(object sender, RoutedEventArgs e)
    {
        if (work != null) { Cancel(); return; }
        var batch = photos.Where(p => p.Selected).ToArray();
        if (batch.Length == 0 || invalidRange) return;
        string? source = (Sources.SelectedItem as Source)?.Folder;
        string root; int layout = LayoutMode.SelectedIndex; bool skip = Skip.IsChecked == true;
        bool groupByFormat = GroupByFormat.IsChecked == true;
        try
        {
            root = Root();
            Engine.CheckPaths(source, root);
            var shown = visible.Where(p => p.Selected).ToArray();
            if (shown.Length < batch.Length)
            {
                choosingScope = true;
                try
                {
                    var dialog = new ScopeWindow(shown.Length, batch.Length);
                    if (dialog.Present(this) != true) return;
                    if (!dialog.IncludeHidden) batch = shown;
                    if (batch.Length == 0) return;
                }
                finally { choosingScope = false; ResumeDiscovery(); }
            }
            SavePreferences();
        }
        catch (Exception ex) { Error(ex); return; }
        var token = Begin("正在準備匯入…"); outcomes = []; Details.Visibility = Visibility.Collapsed;
        PauseThumbnails();
        Progress.Maximum = batch.Length;
        string ending = "匯入完成";
        try
        {
            await thumbGate.WaitAsync(token);
            try
            {
                await Task.Run(() => Engine.Import(batch, root, layout, skip, Log, token, o => Dispatcher.Invoke(() =>
                {
                    outcomes.Add(o); o.Photo.Result = o.State; grouping = true; o.Photo.Selected = o.State == "失敗"; grouping = false;
                    Progress.IsIndeterminate = false; Progress.Value = outcomes.Count;
                    Summary.Text = $"正在匯入　{outcomes.Count:N0} / {batch.Length:N0}";
                }), s => Dispatcher.Invoke(() => Status.Text = s), source, groupByFormat), token);
            }
            finally { thumbGate.Release(); }
        }
        catch (OperationCanceledException) { ending = "已取消"; }
        catch (Exception ex) { ending = "匯入中斷"; Error(ex); }
        finally
        {
            Details.Visibility = outcomes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            int skipped = outcomes.Count(o => o.State == "已略過"), failed = outcomes.Count(o => o.State == "失敗"), warn = outcomes.Count(o => o.State.Contains("紀錄失敗"));
            Status.Text = $"{ending}　已複製 {outcomes.Count - skipped - failed} 個，略過 {skipped} 個，失敗 {failed} 個" + (warn > 0 ? $"，紀錄失敗 {warn} 個" : "");
            ResumeThumbnails();
            ApplyFilter();
            foreach (var tile in realizedTiles) _ = LoadThumbnail(tile);
            End();
        }
    }
    void ShowDetails(object sender, RoutedEventArgs e) => Report("匯入結果", outcomes.Select(o => $"{o.State}　{o.Photo.Name}\n{o.Detail}"));
    void History(object sender, RoutedEventArgs e)
    {
        try { Report("匯入紀錄", Engine.History(Log).Reverse().Select(x => $"{x.When:yyyy/MM/dd HH:mm}　{Engine.Bytes(x.Size)}\n{x.File}")); }
        catch (Exception ex) { Error(ex); }
    }
    void Report(string title, IEnumerable<string> lines)
    {
        var box = new TextBox
        {
            IsReadOnly = true, Text = string.Join("\n\n", lines.DefaultIfEmpty("尚無匯入紀錄。")),
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new(12), BorderThickness = new(0), Background = System.Windows.Media.Brushes.Transparent
        };
        DialogWindow.Create(title, box, Math.Min(700, ActualWidth * .9), Math.Min(540, ActualHeight * .87)).Present(this);
    }
}
