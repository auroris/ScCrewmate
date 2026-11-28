using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScCrewmate.Core;
using ScCrewmate.Windows;

namespace ScCrewmate.Agent;

internal sealed class TrackingLossScreenshots : IAsyncDisposable
{
    private sealed record Frame(long Number, int Width, int[] Pixels);

    private readonly string _directory;
    // Two queued pairs allow a burst of losses without growing memory indefinitely.
    private readonly Channel<(Frame Tracked, Frame Lost)> _pairs = Channel.CreateBounded<(Frame, Frame)>(2);
    private readonly Task _writer;
    private Frame? _tracked;

    public TrackingLossScreenshots(string directory)
    {
        _directory = directory;
        _writer = WritePairsAsync();
    }

    public ValueTask RecordAsync(long? number, TargetCue cue, TurretCapture capture)
    {
        if (number is not { } index)
        {
            _tracked = null;
            return ValueTask.CompletedTask;
        }
        if (cue != TargetCue.None)
        {
            var (width, pixels) = capture.TakeFrame(_tracked?.Pixels);
            _tracked = new(index, width, pixels);
            return ValueTask.CompletedTask;
        }
        if (_tracked is not { } before) return ValueTask.CompletedTask;

        _tracked = null;
        var lost = capture.TakeFrame();
        return _pairs.Writer.WriteAsync((before, new(index, lost.Width, lost.Pixels)));
    }

    private async Task WritePairsAsync()
    {
        await foreach (var (tracked, lost) in _pairs.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(_directory);
                Save(tracked, "tracked");
                Save(lost, "lost");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Cannot save tracking loss at frame {lost.Number} in {_directory}: {error.Message}");
            }
        }
    }

    private void Save(Frame frame, string label)
    {
        int height = frame.Pixels.Length / frame.Width;
        var bitmap = BitmapSource.Create(frame.Width, height, 96, 96, PixelFormats.Bgr32,
            null, frame.Pixels, frame.Width * sizeof(int));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(_directory, $"frame-{frame.Number:D6}-{label}.png");
        var temporary = path + ".tmp";
        try
        {
            using (var file = File.Create(temporary)) encoder.Save(file);
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    public async ValueTask DisposeAsync()
    {
        _pairs.Writer.TryComplete();
        await _writer;
    }
}
