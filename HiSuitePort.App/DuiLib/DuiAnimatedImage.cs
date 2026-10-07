using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;

namespace HiSuitePort.App.DuiLib;

/// <summary>Decode every original GIF frame; stop ticking when detached or hidden.</summary>
public sealed class DuiAnimatedImage : Image
{
    private readonly List<Bitmap> _frames = new();
    private readonly List<int> _durations = new();
    private readonly DispatcherTimer _timer = new();
    private int _frame;
    internal int FrameCount => _frames.Count;

    public DuiAnimatedImage(string path)
    {
        Stretch = Stretch.Uniform;
        using var codec = SKCodec.Create(path);
        if (codec == null) return;
        using var pixels = new SKBitmap(codec.Info);
        var info = codec.FrameInfo;
        int count = Math.Max(1, codec.FrameCount);
        for (int i = 0; i < count; i++)
        {
            var result = codec.GetPixels(pixels.Info, pixels.GetPixels(), new SKCodecOptions(i, i - 1));
            if (result != SKCodecResult.Success) break;
            using var image = SKImage.FromBitmap(pixels);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = encoded.AsStream();
            _frames.Add(new Bitmap(stream));
            _durations.Add(i < info.Length ? Math.Max(20, info[i].Duration) : 100);
        }
        if (_frames.Count == 0) return;
        Source = _frames[0];
        _timer.Interval = TimeSpan.FromMilliseconds(_durations[0]);
        _timer.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible) return;
            _frame = (_frame + 1) % _frames.Count;
            Source = _frames[_frame];
            _timer.Interval = TimeSpan.FromMilliseconds(_durations[_frame]);
        };
        AttachedToVisualTree += (_, _) => { if (_frames.Count > 1) _timer.Start(); };
        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }
}
