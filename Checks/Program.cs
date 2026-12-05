#pragma warning disable WPF0001
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Reflection;
using System.Runtime.InteropServices;
using PhotoImport;
class Check
{
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);
    static void Assert(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("OK " + name); }
    static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T target) yield return target;
            foreach (var item in Visuals<T>(child)) yield return item;
        }
    }
    static void Capture(FrameworkElement el, string file)
    {
        var b = new RenderTargetBitmap((int)el.ActualWidth, (int)el.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var v = new DrawingVisual(); using (var c = v.RenderOpen())
        {
            c.DrawRectangle(SystemParameters.HighContrast ? SystemColors.WindowBrush : ((Window)el).Foreground is SolidColorBrush f && f.Color.R > 140 ? Brushes.DimGray : Brushes.WhiteSmoke, null, new Rect(0, 0, b.Width, b.Height));
            c.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, b.Width, b.Height));
        }
        b.Render(v); var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(b)); using var s = File.Create(file); enc.Save(s);
    }
    [STAThread]
    static void Main()
    {
        string test = Path.Combine(Path.GetTempPath(), "PhotoImport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(test);
        try
        {
            string src = Path.Combine(test, "source"), dest = Path.Combine(test, "target"), log = Path.Combine(test, "log");
            Directory.CreateDirectory(src); Directory.CreateDirectory(dest);
            File.Copy("Checks/sample.heic", Path.Combine(src, "A.HEIC"));
            File.WriteAllText(Path.Combine(src, "B.RAF"), "5678");
            File.Copy("Checks/sample.heic", Path.Combine(src, "C.MOV"));
            File.WriteAllText(Path.Combine(src, "D.txt"), "none");
            File.WriteAllText(Path.Combine(dest, "B.RAF"), "old!");
            Photo[] Scan() => Engine.Scan(new Source("test", src), null, default).OrderBy(p => p.Name).ToArray();
            var batch = Scan(); Assert(batch.Length == 3, "formats");
            var results = new List<Outcome>();
            void Run(Photo[] b, string d, bool skip = true, int layout = 0) => Engine.Import(b, d, layout, skip, log, default, results.Add, _ => { });
            Run(batch, dest); Assert(results.Count(x => x.State == "已略過") == 1 && File.ReadAllText(Path.Combine(dest, "B (2).RAF")) == "5678" && File.ReadAllText(Path.Combine(dest, "B.RAF")) == "old!", "same batch duplicate + collision");
            results.Clear(); Run(batch, Path.Combine(test, "new")); Assert(results.All(x => x.State == "已略過"), "persistent duplicate detection");
            File.Delete(Path.Combine(dest, "A.HEIC")); results.Clear(); Run([batch[0]], dest, true, 2); Assert(results.Single().State == "已匯入" && File.Exists(Path.Combine(dest, batch[0].Date.ToString("yyyy"), batch[0].Date.ToString("MM"), "A.HEIC")), "missing original + nested date");
            results.Clear(); Run([batch[0]], dest, false); Assert(results.Single().State == "已匯入", "explicit repeat");
            File.WriteAllBytes(Path.Combine(dest, "A.HEIC"), new byte[batch[0].Size]); File.WriteAllBytes(Path.Combine(src, "A.HEIC"), new byte[batch[0].Size]);
            results.Clear(); Run([batch[0]], dest); Assert(results.Single().State == "已略過", "pre-existing unlogged duplicate");
            File.WriteAllText(Path.Combine(src, "B.RAF"), "different size"); results.Clear(); Run([batch[1]], dest); Assert(results.Single().State == "失敗", "changed source");
            using var stop = new CancellationTokenSource();
            try { Engine.Import(batch, dest, 0, false, log, stop.Token, results.Add, _ => stop.Cancel()); throw new Exception("no cancellation"); } catch (OperationCanceledException) { }
            Assert(!Directory.EnumerateFiles(dest, "*.partial", SearchOption.AllDirectories).Any() && Scan().Length == 3, "cancel + cleanup + originals retained");
            try { Engine.CheckPaths(src, Path.Combine(src, "child")); throw new Exception(); } catch (IOException) { Console.WriteLine("OK nested guard"); }
            try { Engine.Destination(dest, ".."); throw new Exception(); } catch (IOException) { Console.WriteLine("OK traversal guard"); }
            var above = Path.Combine(test, "above");
            var below = Path.Combine(above, "below"); Directory.CreateDirectory(below);
            var own = Path.Combine(below, "own.jpg"); File.WriteAllText(own, "abcdefgh");
            results.Clear();
            Engine.Import([new Photo(own, 8, DateTime.Today)], above, 0, true, log, default, results.Add, _ => { }, below);
            Assert(File.Exists(Path.Combine(above, "own.jpg")), "parent destination excludes source");
            var formats = Path.Combine(test, "formats");
            results.Clear();
            var formatBatch = Scan().Append(new Photo(own, 8, DateTime.Today)).ToArray();
            Engine.Import(formatBatch, formats, 0, false, log, default, results.Add, _ => { }, groupByFormat: true);
            Assert(new[] { "HEIC/A.HEIC", "RAF/B.RAF", "MOV/C.MOV", "JPEG/own.jpg" }
                .All(file => File.Exists(Path.Combine(formats, file))), "format folders with JPEG alias");
            results.Clear();
            Engine.Import(formatBatch, formats, 0, true, log, default, results.Add, _ => { }, groupByFormat: true);
            Assert(results.Count == formatBatch.Length && results.All(x => x.State == "已略過"), "duplicates across format subfolders");
            var app = new App(); app.ThemeMode = ThemeMode.System;
            var w = new MainWindow(Path.Combine(test, "settings")) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000, ShowInTaskbar = false };
            w.ContentRendered += async (_, _) =>
            {
                try
                {
                    await Task.Delay(650);
                    Console.WriteLine("device status " + ((TextBlock)w.FindName("Status")).Text);
                    int hr = DwmGetWindowAttribute(new WindowInteropHelper(w).Handle, 38, out int mode, 4);
                    Console.WriteLine($"DWM hr={hr}, backdrop={mode}");
                    var picker = (ComboBox)w.FindName("Sources");
                    Console.WriteLine("Detected: " + (picker.SelectedItem as Source)?.Label);
                    if (Environment.GetEnvironmentVariable("EXPECT_CAMERA") is string expected)
                        Assert((picker.SelectedItem as Source)?.Label == expected && ((TextBlock)w.FindName("EmptyTitle")).Text == expected, "connected camera title");
                    var refresh = (Button)w.FindName("RefreshButton");
                    Assert(refresh.ActualWidth == 32 && refresh.ActualHeight == 32, "square refresh button");
                    Assert(Engine.DeviceLabel("MTP USB Device","Digital Camera","X-T5","FUJIFILM")=="FUJIFILM X-T5", "model fallback");
                    Capture(w, "empty.png");
                    if (Environment.GetEnvironmentVariable("TEST_DEVICE_PREVIEW") == "1")
                    {
                        var scan = (Button)w.FindName("ScanButton");
                        scan.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var gallery = (ItemsControl)w.FindName("Gallery");
                        for (int i=0;i<300 && gallery.Items.OfType<PhotoRow>().SelectMany(row=>row.Files).Count(p=>p.Thumb!=null)<4;i++) await Task.Delay(100);
                        var rows = gallery.Items.OfType<PhotoRow>().SelectMany(row=>row.Files).ToArray();
                        Console.WriteLine($"Camera files {rows.Length}, dates {gallery.Items.OfType<DayHeader>().Count()}, loaded {rows.Count(p=>p.Thumb!=null)}");
                        Assert(rows.Count(p=>p.Thumb!=null)>=4,"camera gallery thumbnails");
                        var scroll = Visuals<ScrollViewer>(gallery).First();
                        bool Shown(Image image) => image.Source is BitmapSource && image.ActualWidth>0 && image.TranslatePoint(new Point(0,0),gallery).Y is > 0 and < 440;
                        await Task.Delay(200);
                        var initial = Visuals<Image>(gallery).Where(Shown).Select(i=>i.DataContext).ToHashSet();
                        Assert(initial.Count>0,"rendered USB images");
                        scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * .5);
                        await Task.Delay(400);
                        for (int i=0;i<100 && !Visuals<Image>(gallery).Any(img=>Shown(img) && !initial.Contains(img.DataContext));i++) await Task.Delay(100);
                        Assert(scroll.VerticalOffset>0 && Visuals<Image>(gallery).Any(img=>Shown(img) && !initial.Contains(img.DataContext)), "camera thumbnails after scrolling");
                        var gate = (SemaphoreSlim)typeof(MainWindow).GetField("thumbGate",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w)!;
                        await gate.WaitAsync();
                        try {
                            foreach (var ext in new[]{"JPG","DNG"})
                            {
                                var item = rows.FirstOrDefault(p=>p.Ext==ext);
                                if (item==null) continue;
                                var small=await Task.Run(()=>Preview.Load(item,false,default));
                                Assert(small.PixelWidth==320 && small.PixelHeight>1,ext+" thumbnail");
                                if(ext is "JPG" or "DNG"){
                                    var large=await Task.Run(()=>Preview.Load(item,true,default));
                                    Assert(large.PixelWidth==1920 && large.PixelHeight>1,ext+" camera large preview");
                                }
                            }
                        } finally {gate.Release();}
                    }
                    if (Environment.GetEnvironmentVariable("BUILD_ICON") == "1")
                    {
                        var icon = ((Viewbox)((StackPanel)w.FindName("Empty")).Children[0]).Child;
                        using var ico = new BinaryWriter(File.Create("PhotoImport/app.ico"));
                        int[] sizes = [16, 24, 32, 48, 64, 128, 256];
                        ico.Write((short)0); ico.Write((short)1); ico.Write((short)sizes.Length);
                        var frames = new List<byte[]>(); int offset = 6 + 16 * sizes.Length;
                        foreach (int size in sizes)
                        {
                            var v = new DrawingVisual(); using (var c = v.RenderOpen()) c.DrawRectangle(new VisualBrush(icon), null, new(0, size * .095, size, size * .81));
                            var b = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32); b.Render(v);
                            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(b)); using var ms = new MemoryStream(); png.Save(ms);
                            var bytes = ms.ToArray(); frames.Add(bytes);
                            ico.Write((byte)size); ico.Write((byte)size); ico.Write((short)0); ico.Write((short)1); ico.Write((short)32); ico.Write(bytes.Length); ico.Write(offset); offset += bytes.Length;
                        }
                        foreach (var frame in frames) ico.Write(frame);
                    }
                    File.Copy("Checks/sample.heic", Path.Combine(src, "A.HEIC"), true);
                    using (var stream = File.OpenRead(Path.Combine(src, "A.HEIC")))
                    {
                        var b = new BitmapImage(); b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 320; b.StreamSource = stream; b.EndInit(); b.Freeze();
                        Assert(b.PixelWidth == 320, "HEIC preview via Windows codec");
                    }
                    var enc = new PngBitmapEncoder(); var dv = new DrawingVisual(); using (var c = dv.RenderOpen())
                    {
                        c.DrawRectangle(Brushes.CornflowerBlue, null, new(0, 0, 240, 150)); c.DrawEllipse(Brushes.Gold, null, new(165, 55), 26, 26);
                    }
                    var bmp = new RenderTargetBitmap(240, 150, 96, 96, PixelFormats.Pbgra32); bmp.Render(dv); enc.Frames.Add(BitmapFrame.Create(bmp));
                    using (var file = File.Create(Path.Combine(src, "Sample.png"))) enc.Save(file);
                    for (int i = 0; i < 23; i++) File.Copy(Path.Combine(src, "Sample.png"), Path.Combine(src, $"DSCF{i:0000}.png"));
                    for (int i=0;i<23;i++) File.SetLastWriteTime(Path.Combine(src,$"DSCF{i:0000}.png"), DateTime.Today.AddDays(-1-i/8).AddHours(10));
                    typeof(MainWindow).GetMethod("Choose", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, [src]);
                    await Task.Delay(1100); Capture(w, "gallery.png");
                    Assert(((Button)w.FindName("Start")).IsEnabled, "scan + selection");
                    var headers = ((ItemsControl)w.FindName("Gallery")).Items.OfType<DayHeader>().ToList();
                    Assert(headers.Count>=4 && headers.Select(x=>x.Date).SequenceEqual(headers.Select(x=>x.Date).OrderDescending()), "descending days");
                    var dayButton = new Button {DataContext=headers[0]};
                    void ToggleDay()=>typeof(MainWindow).GetMethod("SelectDay",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(w,[dayButton,new RoutedEventArgs()]);
                    ToggleDay();
                    Assert(headers[0].Files.All(p=>!p.Selected) && headers[1].Files.All(p=>p.Selected),"toggle only one day");
                    ToggleDay();
                    w.Width = 810; w.Height = 565; await Task.Delay(350); Capture(w, "narrow.png");
                    var output = Path.Combine(test, "ui");
                    typeof(MainWindow).GetMethod("SetTargetFolder", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, [output]);
                    var beforeImport = new MainWindow(Path.Combine(test, "settings"));
                    Assert(((TextBlock)beforeImport.FindName("Location")).Text == output, "destination remembered before import");
                    beforeImport.Close();
                    ((TextBox)w.FindName("Sub")).Text = "旅行";
                    var start = (Button)w.FindName("Start");
                    var groupByFormat = (CheckBox)w.FindName("GroupByFormat");
                    Assert(groupByFormat.IsChecked == false, "format grouping is opt-in");
                    groupByFormat.IsChecked = true;
                    var dates = (ComboBox)w.FindName("Dates");
                    var from = (DatePicker)w.FindName("FromDate");
                    var to = (DatePicker)w.FindName("ToDate");
                    var grid = (ItemsControl)w.FindName("Gallery");
                    int VisibleCount() => grid.Items.OfType<DayHeader>().Sum(h => h.Files.Length);
                    dates.SelectedIndex = 1;
                    from.SelectedDate = DateTime.Today.AddDays(-1);
                    to.SelectedDate = DateTime.Today.AddDays(-2);
                    Assert(!start.IsEnabled && VisibleCount()==0, "reject inverted dates");
                    from.SelectedDate = to.SelectedDate;
                    Assert(start.IsEnabled && VisibleCount()==8, "single day inclusive");
                    to.SelectedDate = DateTime.Today.AddDays(-1);
                    Assert(VisibleCount()==16, "both range boundaries included");
                    var excluded = grid.Items.OfType<DayHeader>().First().Files.First();
                    excluded.Selected=false;
                    await Task.Delay(250);
                    Capture(w,"range.png");
                    w.Width=1100;w.Height=742;
                    await Task.Delay(250);
                    Capture(w,"range-wide.png");
                    async Task ChooseScope(string control, int shown, int all)
                    {
                        bool valid=false;
                        var dispatcher = w.Dispatcher.InvokeAsync(() =>
                        {
                            var dialog = w.OwnedWindows.OfType<ScopeWindow>().Single();
                            var only = (Button)dialog.FindName("ShownOnly");
                            var every = (Button)dialog.FindName("AllChecked");
                            valid = only.Content.ToString()!.Contains($"（{shown} 個）") && every.Content.ToString()!.Contains($"（{all} 個）") && only.IsEnabled==(shown>0);
                            if(control=="ShownOnly")
                            {
                                Capture(dialog,"scope.png");
                                DwmGetWindowAttribute(new WindowInteropHelper(dialog).Handle,38,out int backdrop,4);
                                Console.WriteLine($"Scope backdrop={backdrop}");
                            }
                            ((Button)dialog.FindName(control)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if(dialog.IsVisible)dialog.Close();
                        },System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await dispatcher.Task;
                        Assert(valid,"scope counts " + control);
                        for (int i = 0; i < 120 && !((Grid)w.FindName("Workspace")).IsEnabled; i++) await Task.Delay(100);
                    }
                    await ChooseScope("CancelScope",15,26);
                    Assert(!Directory.Exists(output) && !excluded.Selected, "cancel keeps selection and writes nothing");
                    await ChooseScope("ShownOnly",15,26);
                    Assert(((TextBlock)w.FindName("Status")).Text.Contains("略過 14 個") && excluded.Result=="" && headers[0].Files.All(p=>p.Selected), "only checked visible files processed");
                    await ChooseScope("AllChecked",0,11);
                    Assert(headers.SelectMany(h=>h.Files).All(p=>!p.Selected) && excluded.Result=="", "all checked including hidden, unchecked excluded");
                    dates.SelectedIndex = 2;
                    Assert(VisibleCount()==headers[0].Files.Length, "single date shortcut");
                    Console.WriteLine(((TextBlock)w.FindName("Status")).Text);
                    var imported = Directory.GetFiles(Path.Combine(output, "旅行"), "*", SearchOption.AllDirectories);
                    Assert(imported.Length == 3 && imported.All(path =>
                    {
                        var parts = Path.GetRelativePath(Path.Combine(output, "旅行"), path).Split(Path.DirectorySeparatorChar);
                        return parts.Length == 3 && DateTime.TryParseExact(parts[0], "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out _)
                            && parts[1] == Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                    }), "UI import under date and format folders");
                    var reopened = new MainWindow(Path.Combine(test, "settings"));
                    Assert(((CheckBox)reopened.FindName("GroupByFormat")).IsChecked == true, "format preference restored");
                    Assert(((TextBlock)reopened.FindName("Location")).Text == output &&
                        ((TextBox)reopened.FindName("Sub")).Text == "", "only base destination remembered");
                    reopened.Close();
                    async Task VerifyDialog(string method, object[] arguments)
                    {
                        bool displayed = false;
                        var check = w.Dispatcher.InvokeAsync(() =>
                        {
                            var dialog = w.OwnedWindows.OfType<DialogWindow>().Single();
                            try
                            {
                                displayed = dialog.IsVisible && dialog.ActualHeight>100 && ((Border)w.FindName("Dimming")).IsVisible;
                                Capture(dialog,method+".png");
                                Visuals<Button>(dialog).First(b=>b.IsCancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            } finally { if (dialog.IsVisible) dialog.Close(); }
                        },System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        typeof(MainWindow).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(w,arguments);
                        await check.Task;
                        Assert(displayed && !((Border)w.FindName("Dimming")).IsVisible,"dialog open + close " + method);
                    }
                    await VerifyDialog("History",[w,new RoutedEventArgs()]);
                    await VerifyDialog("ShowDetails",[w,new RoutedEventArgs()]);
                    await VerifyDialog("PreviewPhoto",[new Button{ DataContext=excluded }, new RoutedEventArgs()]);
                    await VerifyDialog("Error",[new IOException("請選擇來源資料夾以外的匯入位置。")]);
                    Console.WriteLine("UI OK");
                }
                catch (Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }
                finally { w.Close(); app.Shutdown(); }
            };
            app.Run(w);
        }
        finally { if (Path.GetDirectoryName(test) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(test).StartsWith("PhotoImport-")) Directory.Delete(test, true); }
    }
}
