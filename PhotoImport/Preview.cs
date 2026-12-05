using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;

namespace PhotoImport;

public sealed class DayHeader(DateTime date, Photo[] files) : INotifyPropertyChanged
{
    public DateTime Date => date;
    public Photo[] Files => files;
    public string Title => date.ToString("yyyy 年 M 月 d 日");
    public string Total => $"{files.Length:N0} 個項目";
    public string Action => files.All(p => p.Selected) ? "取消當日全選" : "全選當日";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new(nameof(Action)));
}

public sealed record PhotoRow(Photo[] Files);

public static class Preview
{
    public static BitmapSource Load(Photo photo, bool large, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!large && photo.OnDevice)
            return Decode(photo.Preview(), 320, token);
        if (photo.OnDevice && photo.Size > 192L * 1024 * 1024)
            throw new IOException("檔案太大，無法在記憶體中預覽。");
        return Decode(photo.Read(), large ? 1920 : 320, token);
    }

    static BitmapSource Decode(Stream input, int width, CancellationToken token)
    {
        using (input)
        {
            using var buffer = input.CanSeek ? null : new MemoryStream();
            if (buffer != null)
            {
                var block = new byte[65536];
                int n;
                while ((n = input.Read(block, 0, block.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (buffer.Length + n > 192L * 1024 * 1024) throw new IOException("預覽超過大小限制。");
                    buffer.Write(block, 0, n);
                }
                buffer.Position = 0;
            }
            token.ThrowIfCancellationRequested();
            var b = new BitmapImage();
            b.BeginInit();
            b.CacheOption = BitmapCacheOption.OnLoad;
            b.DecodePixelWidth = width;
            b.StreamSource = buffer ?? input;
            b.EndInit();
            b.Freeze();
            return b;
        }
    }
}
