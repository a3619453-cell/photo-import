using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using MediaDevices;
using System.ComponentModel;
using System.Windows.Media.Imaging;
using System.Globalization;

namespace PhotoImport;

public sealed record Source(string Label, string? Folder, string? Id = null);
public sealed class Photo(string path, long size, DateTime time, MediaFileInfo? deviceFile = null) : INotifyPropertyChanged
{
    public string PathName => path;
    public string Name => Path.GetFileName(path);
    public string Ext => Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
    public string Kind => Engine.Formats.GetValueOrDefault(Ext, "");
    public DateTime Date { get; set; } = time;
    public DateTime Modified { get; } = time;
    public long Size => size;
    public string Caption => $"{Date:HH:mm}   ·   {Engine.Bytes(Size)}";
    public string Detail => $"{path}\n{Date:yyyy/MM/dd HH:mm:ss}   {Size:N0} 位元組\n{Result}";
    public bool OnDevice => deviceFile != null;
    public Stream Read() => deviceFile != null ? deviceFile.OpenRead() : File.OpenRead(path);
    public Stream Preview() => deviceFile != null ? deviceFile.OpenThumbnail() : File.OpenRead(path);
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Selected { get => field; set { if (field == value) return; field = value; Changed(nameof(Selected)); } } = true;
    public BitmapSource? Thumb { get => field; set { field = value; Changed(nameof(Thumb)); } }
    public string Result { get => field; set { field = value; Changed(nameof(Result)); Changed(nameof(Detail)); } } = "";
    void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}

public record Entry(string Hash, string File, DateTime When, long Size);
public record Outcome(Photo Photo, string State, string Detail);
public static class Engine
{
    public static readonly Dictionary<string, string> Formats = new();
    static Engine()
    {
        void Add(string k, string list) { foreach (var e in list.Split(' ')) Formats[e] = k; }
        Add("相片", "JPG JPEG JPE HEIC HEIF HIF AVIF PNG WEBP TIF TIFF BMP GIF JXL MPO");
        Add("RAW", "RAF DNG ARW CR2 CR3 CRW NEF NRW ORF RW2 PEF SRW RAW RWL 3FR IIQ");
        Add("影片", "MP4 MOV M4V MTS M2TS AVI WMV MKV 3GP MPG MPEG MXF WEBM");
    }
    public static string Bytes(long n) => n >= 1073741824 ? $"{n / 1073741824d:0.##} GB" : n >= 1048576 ? $"{n / 1048576d:0.#} MB" : $"{n / 1024d:0.#} KB";
    public static string DeviceLabel(string? friendly, string? description, string? model, string? manufacturer)
    {
        static bool Specific(string? value) => !string.IsNullOrWhiteSpace(value) &&
            value.Trim().ToLowerInvariant() is not ("camera" or "digital camera" or "mtp" or "ptp" or "mtp device" or "mtp usb device" or "usb camera" or "portable device" or "數位相機" or "相機" or "可攜式裝置");
        var names = new[] { model, friendly, description }.Where(Specific).Select(s => s!.Trim()).ToList();
        var label = names.FirstOrDefault(s => s.Any(char.IsDigit)) ?? names.FirstOrDefault() ?? "可攜式裝置";
        var brand = manufacturer?.Trim().Split(' ')[0];
        if (label != "可攜式裝置" && !string.IsNullOrEmpty(brand) && !brand.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
            && !label.Contains(brand, StringComparison.OrdinalIgnoreCase) && (label == model?.Trim() || !label.Contains(' ')))
            return $"{brand} {label}";
        return label;
    }
    public static List<Source> Devices()
    {
        var sources = new List<Source>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && (d.DriveType == DriveType.Removable || Directory.Exists(Path.Combine(d.Name, "DCIM"))))
                    sources.Add(new($"{d.VolumeLabel} ({d.Name})", d.Name));
            }
            catch (IOException) { }
        }
        foreach (var d in (MediaDeviceManager.Instance.GetDevices() ?? []))
        {
            if (string.IsNullOrEmpty(d.DeviceId) || d.DeviceId.StartsWith(@"\\?\swd#wpdbusenum#{", StringComparison.OrdinalIgnoreCase)) continue;
            sources.Add(new(DeviceLabel(d.FriendlyName, d.Description, null, d.Manufacturer), null, d.DeviceId));
        }
        return sources;
    }
    public static MediaDevice Connect(string id)
    {
        var d = (MediaDeviceManager.Instance.GetDevices() ?? []).FirstOrDefault(x => x.DeviceId == id) ?? throw new IOException("裝置已移除，請重新連接。");
        try { d.Connect(MediaDeviceAccess.GenericRead); return d; } catch { d.Dispose(); throw; }
    }
    static readonly EnumerationOptions Options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
    public static IEnumerable<Photo> Scan(Source source, MediaDevice? device, CancellationToken token)
    {
        if (device != null)
        {
            foreach (var f in device.GetRootDirectory().EnumerateFiles("*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                var p = new Photo(f.FullName, (long)f.Length, f.LastWriteTime ?? f.CreationTime ?? DateTime.Today, f);
                p.Date = f.DateAuthored ?? p.Modified;
                if (p.Kind != "") yield return p;
            }
        }
        else
        {
            foreach (var f in new DirectoryInfo(source.Folder!).EnumerateFiles("*", Options))
            {
                token.ThrowIfCancellationRequested();
                if (!Formats.ContainsKey(f.Extension.TrimStart('.').ToUpperInvariant())) continue;
                var p = new Photo(f.FullName, f.Length, f.LastWriteTime);
                if (p.Kind != "影片") p.Date = Taken(f.FullName) ?? p.Modified;
                yield return p;
            }
        }
    }
    static DateTime? Taken(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            var m = BitmapFrame.Create(s, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Metadata as BitmapMetadata;
            if (DateTime.TryParse(m?.DateTaken, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date)) return date;
        }
        catch (Exception) { }
        return null;
    }
    public static IEnumerable<Entry> History(string log)
    {
        if (!File.Exists(log)) yield break;
        foreach (var line in File.ReadLines(log))
        {
            Entry? e;
            try { e = JsonSerializer.Deserialize<Entry>(line); } catch (JsonException) { continue; }
            if (e?.Hash != null && e.File != null) yield return e;
        }
    }
    public static string Destination(string folder, string sub)
    {
        if (sub.Length > 0 && (sub.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || sub.EndsWith('.') || sub != sub.Trim()))
            throw new IOException("請輸入單一資料夾名稱，結尾不能有空格或句點。");
        return Path.GetFullPath(Path.Combine(folder, sub));
    }
    public static void CheckPaths(string? source, string target)
    {
        if (source == null) return;
        string Norm(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)).TrimEnd('\\') + "\\";
        if (Norm(target).StartsWith(Norm(source), StringComparison.OrdinalIgnoreCase))
            throw new IOException("請選擇來源資料夾以外的匯入位置。");
    }
    static string Digest(string path, CancellationToken token)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashDataAsync(s, token).AsTask().GetAwaiter().GetResult());
    }
    public static void Import(Photo[] batch, string root, int layout, bool skip, string log, CancellationToken token, Action<Outcome> report, Action<string> status, string? source = null, bool groupByFormat = false)
    {
        CheckPaths(source, root);
        string? prefix = source == null ? null : Path.GetFullPath(source).TrimEnd('\\') + "\\";
        var originals = batch.Where(p => !p.OnDevice).Select(p => Path.GetFullPath(p.PathName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Original(string path) => originals.Contains(path) || (prefix != null && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        var known = new Dictionary<string, List<string>>();
        var existing = new Dictionary<long, List<string>>();
        void Add<T>(Dictionary<T, List<string>> map, T key, string file) where T : notnull
        {
            if (!map.TryGetValue(key, out var paths)) map[key] = paths = [];
            paths.Add(file);
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        if (skip)
        {
            status("正在比對匯入紀錄和目的地檔案…");
            var sizes = batch.Select(p => p.Size).ToHashSet();
            foreach (var e in History(log)) { token.ThrowIfCancellationRequested(); if (sizes.Contains(e.Size) && !Original(e.File)) Add(known, e.Hash, e.File); }
            foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", Options))
            {
                token.ThrowIfCancellationRequested();
                if (sizes.Contains(f.Length) && !Original(f.FullName)) Add(existing, f.Length, f.FullName);
            }
        }
        var hashes = new Dictionary<string, (long ticks, string hash)>(StringComparer.OrdinalIgnoreCase);
        string? Match(string hash, long size)
        {
            foreach (var file in (known.GetValueOrDefault(hash) ?? []).Concat(existing.GetValueOrDefault(size) ?? []))
            {
                token.ThrowIfCancellationRequested();
                var f = new FileInfo(file);
                if (!f.Exists || f.Length != size) continue;
                if (!hashes.TryGetValue(file, out var h) || h.ticks != f.LastWriteTimeUtc.Ticks)
                    hashes[file] = h = (f.LastWriteTimeUtc.Ticks, Digest(file, token));
                if (h.hash == hash) return file;
            }
            return null;
        }
        int i = 0;
        foreach (var p in batch)
        {
            token.ThrowIfCancellationRequested();
            status($"{++i} / {batch.Length}　{p.Name}");
            var tmp = Path.Combine(root, $".{Guid.NewGuid():N}.partial");
            bool created = false;
            try
            {
                if (p.Size <= 0) throw new IOException("無法確認檔案大小，請檢查來源。");
                if (p.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException("檔名含有無效字元。");
                using var input = p.Read();
                if (!p.OnDevice && skip && existing.ContainsKey(p.Size) && input.Length == p.Size)
                {
                    var fingerprint = Convert.ToHexString(SHA256.HashDataAsync(input, token).AsTask().GetAwaiter().GetResult());
                    if (Match(fingerprint, p.Size) is string match) { report(new(p, "已略過", match)); continue; }
                    input.Position = 0;
                }
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    byte[] buffer = new byte[131072];
                    int n;
                    while ((n = input.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        sha.AppendData(buffer, 0, n); output.Write(buffer, 0, n);
                    }
                    output.Flush(true);
                    if (output.Length != p.Size) throw new IOException("檔案大小與掃描結果不符，請重新掃描。");
                }
                var hash = Convert.ToHexString(sha.GetHashAndReset());
                if (skip && Match(hash, p.Size) is string prior) { report(new(p, "已略過", prior)); continue; }
                if (Digest(tmp, token) != hash) throw new IOException("複製驗證失敗，請重試。");
                var date = p.OnDevice ? Taken(tmp) ?? p.Date : p.Date;
                var dir = Path.Combine(root, layout switch { 1 => date.ToString("yyyy-MM-dd"), 2 => date.ToString(@"yyyy\\MM"), 3 => DateTime.Today.ToString("yyyy-MM-dd"), _ => "" });
                if (groupByFormat)
                {
                    var format = p.Ext;
                    var folder = format switch
                    {
                        "JPG" or "JPE" => "JPEG",
                        _ when Formats.ContainsKey(format) => format,
                        _ => "其他"
                    };
                    dir = Path.Combine(dir, folder);
                }
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, p.Name);
                for (int j = 2; File.Exists(dest) || Directory.Exists(dest); j++)
                    dest = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(p.Name)} ({j}){Path.GetExtension(p.Name)}");
                File.SetLastWriteTime(tmp, p.Modified);
                token.ThrowIfCancellationRequested();
                File.Move(tmp, dest); created = false;
                Add(known, hash, dest);
                try { File.AppendAllText(log, JsonSerializer.Serialize(new Entry(hash, dest, DateTime.Now, p.Size)) + "\n"); }
                catch (Exception ex) { report(new(p, "已複製，紀錄失敗", dest + "　" + ex.Message)); continue; }
                report(new(p, "已匯入", dest));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { report(new(p, "失敗", e.Message)); }
            finally { if (created) File.Delete(tmp); }
        }
    }
}
