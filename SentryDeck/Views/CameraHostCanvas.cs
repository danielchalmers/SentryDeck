using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FlyleafLib.Controls.WPF;

namespace SentryDeck;

/// <summary>
/// Keeps the native video windows attached while the camera slots change.
/// A shared overlay shows the destination layout while the players resize underneath it.
/// </summary>
internal sealed class CameraHostCanvas : Canvas
{
    private const int MoveHostsOnFrame = 3;
    private const int MaxPreviewMilliseconds = 250;

    private FlyleafSharedOverlay _preview;
    private Dictionary<FlyleafHost, Grid> _slots = [];
    private long _started;
    private long _lastPreview;
    private int _previewFrames;
    private long _resizedAt;

    public CameraHostCanvas()
    {
        LayoutUpdated += (_, _) =>
        {
            if (_started == 0 || _previewFrames >= MoveHostsOnFrame)
                PositionHosts();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                CancelTransition();
        };
    }

    internal void AttachPreview(Grid viewport, Action<FlyleafHost> selectCamera)
    {
        _preview = new FlyleafSharedOverlay { Focusable = false };
        _preview.Overlay.ShowActivated = false;

        // A click during the handoff belongs to the visible grid cell, even if the old camera is still underneath.
        _preview.Overlay.MouseLeftButtonUp += (_, e) =>
        {
            var point = e.GetPosition(_preview.Overlay);
            foreach (var (host, bounds) in ViewportSlots())
            {
                if (bounds.Contains(point))
                {
                    selectCamera(host);
                    e.Handled = true;
                    break;
                }
            }
        };
        viewport.Children.Add(_preview);
    }

    private IEnumerable<(FlyleafHost Host, Rect Bounds)> ViewportSlots()
    {
        foreach (var (host, slot) in _slots)
        {
            // Use the real slot bounds for both drawing and input, excluding the selector strip.
            if (slot.IsVisible && slot.IsDescendantOf(_preview.Parent) && slot.ActualWidth > 0 && slot.ActualHeight > 0)
                yield return (host, new Rect(slot.TranslatePoint(new Point(), _preview), slot.RenderSize));
        }
    }

    internal void SetSlots(IEnumerable<(FlyleafHost Host, Grid Slot)> slots)
    {
        _slots = slots.ToDictionary(pair => pair.Host, pair => pair.Slot);
        // Initial layout can run before any camera has decoded a frame.
        if (!IsVisible || !_slots.Keys.Any(host => host.Player?.CanPlay == true))
        {
            CancelTransition();
            return;
        }

        // Selection changes before WPF measures the newly visible grid or single-camera view.
        if (_started == 0)
            CompositionTarget.Rendering += OnRendering;

        _started = Stopwatch.GetTimestamp();
        _lastPreview = 0;
        _previewFrames = 0;
        _resizedAt = 0;
    }

    private void OnRendering(object sender, EventArgs e)
    {
        if (_started == 0)
            return;

        var elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        if (_lastPreview == 0 || (Stopwatch.GetElapsedTime(_lastPreview).TotalMilliseconds >= 33
            && _slots.Keys.Any(host => host.Player?.IsPlaying == true)))
        {
            UpdatePreview();
        }

        // If a decoder has no frame yet, keep the previous view until we have a complete preview.
        if (_lastPreview == 0 && elapsed < MaxPreviewMilliseconds)
            return;

        // Let WPF present the overlay before moving any native surface.
        if (++_previewFrames < MoveHostsOnFrame)
            return;

        if (_previewFrames == MoveHostsOnFrame)
        {
            // Updating native window bounds can re-enter Rendering.
            _started = Stopwatch.GetTimestamp();
            PositionHosts();
            UpdateLayout();
            _preview.BringToFront();
            return;
        }

        // A stopped camera may never present a new frame.
        if (elapsed < MaxPreviewMilliseconds)
        {
            if (!PlayersMatchSlots())
            {
                _resizedAt = 0;
                return;
            }

            // Flyleaf reports the new size before presenting it. Allow two 25 fps frames after the last resize.
            if (_resizedAt == 0)
                _resizedAt = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_resizedAt).TotalMilliseconds < 80)
                return;
        }

        CancelTransition();
    }

    private bool PlayersMatchSlots()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (host, slot) in _slots)
        {
            if (host.Player is not { CanPlay: true, Renderer: { } renderer } || !slot.IsVisible)
                continue;

            if (renderer.ControlWidth != Math.Round(slot.ActualWidth * dpi.DpiScaleX)
                || renderer.ControlHeight != Math.Round(slot.ActualHeight * dpi.DpiScaleY))
            {
                return false;
            }
        }

        return true;
    }

    private void UpdatePreview()
    {
        if (!_preview.IsVisible || _preview.ActualWidth <= 0 || _preview.ActualHeight <= 0)
            return;

        var drawing = new DrawingGroup();
        var bounds = new Rect(_preview.RenderSize);

        // Bound the combined GPU readback for the entire viewport, including all four grid cells.
        var scale = Math.Min(VisualTreeHelper.GetDpi(this).DpiScaleX, 1024 / bounds.Width);
        using (var context = drawing.Open())
        {
            context.DrawRectangle(Brushes.Black, null, bounds);
            foreach (var (host, rect) in ViewportSlots())
            {
                if (host.Player is not { CanPlay: true, Renderer: { } renderer })
                    continue;

                var width = (uint)Math.Max(1, Math.Round(rect.Width * scale));
                if (renderer.TakeSnapshotBitmapSource(width) is not { } frame)
                    return;

                context.DrawRectangle(new ImageBrush(frame) { Stretch = Stretch.Uniform }, null, rect);
            }
        }

        if (drawing.Children.Count > 1)
        {
            _lastPreview = Stopwatch.GetTimestamp();
            _preview.Overlay.Background = new DrawingBrush(drawing);
            _preview.BringToFront();
        }
    }

    internal void CancelTransition()
    {
        if (_started == 0)
            return;

        CompositionTarget.Rendering -= OnRendering;
        _started = 0;
        _preview.Overlay.Background = Brushes.Transparent;
    }

    private void PositionHosts()
    {
        if (!IsVisible)
            return;

        foreach (FlyleafHost host in Children)
        {
            if (!_slots.TryGetValue(host, out var slot) || !slot.IsVisible)
            {
                host.Visibility = Visibility.Hidden;
                continue;
            }

            var point = slot.TranslatePoint(new Point(), this);
            SetLeft(host, point.X);
            SetTop(host, point.Y);
            host.Width = slot.ActualWidth;
            host.Height = slot.ActualHeight;
            host.Visibility = Visibility.Visible;
        }
    }
}
