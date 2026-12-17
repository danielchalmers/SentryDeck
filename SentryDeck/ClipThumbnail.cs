using System.IO;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace SentryDeck;

public sealed class ClipThumbnail : Image
{
    private static readonly ThumbnailCache Cache = new();
    private CancellationTokenSource _pending;

    public ClipThumbnail()
    {
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => Clear();
        DataContextChanged += (_, _) => Refresh();
    }

    private void Clear()
    {
        _pending?.Cancel();
        _pending = null;
        Source = null;
    }

    private async void Refresh()
    {
        Clear();
        if (!IsLoaded || DataContext is not CamClip clip)
            return;

        using var request = new CancellationTokenSource();
        _pending = request;
        try
        {
            var image = await Cache.LoadAsync(clip.ThumbnailPath, request.Token);
            // A recycled row can belong to another clip by the time the decoder finishes.
            if (!request.IsCancellationRequested)
                Source = image;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        finally
        {
            if (_pending == request)
                _pending = null;
        }
    }
}

internal sealed class ThumbnailCache
{
    private const int Capacity = 64;
    private readonly SemaphoreSlim _workers = new(2);
    // Each scan creates a new thumbnail path object, so replacing footage at the same path invalidates the image.
    private readonly Dictionary<string, BitmapImage> _images = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<string> _order = new();

    public async Task<BitmapImage> LoadAsync(string path, CancellationToken token)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        lock (_images)
        {
            if (_images.TryGetValue(path, out var cached))
                return cached;
        }

        await _workers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var image = await Task.Run(() => Decode(path), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_images)
            {
                if (image is not null && _images.TryAdd(path, image))
                {
                    _order.Enqueue(path);
                    if (_order.Count > Capacity)
                        _images.Remove(_order.Dequeue());
                }
            }

            return image;
        }
        finally
        {
            _workers.Release();
        }
    }

    private static BitmapImage Decode(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            // Decode from a stream, not UriSource: for a URI, WPF first asks URLMON which security zone the file belongs to, and that COM round trip cost the UI thread about a second across the first screen of the clip list at startup.
            // OnLoad reads the whole image during EndInit, so the stream can be closed right after.
            // No IgnoreImageCache: the image cache is keyed by URI, and with only a stream WPF throws trying to evict a null key.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 192;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
