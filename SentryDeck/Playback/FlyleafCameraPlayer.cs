using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Threading;
using FlyleafLib;
using FlyleafLib.Controls.WPF;
using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaPlayer;
using Serilog;
using DecoderStatus = FlyleafLib.MediaFramework.Status;

namespace SentryDeck;

/// <summary>
/// Flyleaf-backed player for one camera view.
/// </summary>
/// <remarks>
/// Flyleaf's Play, Pause, Stop, and Open block the calling thread until its worker threads wind down, and it raises PlaybackStopped from its own play thread.
/// Calling those on the UI thread while a play-thread callback waits on the UI thread deadlocks the app, so every command runs on the thread pool and every event is posted back to the UI dispatcher.
/// Commands for one camera are serialized, because Flyleaf's own locking assumes one caller at a time.
/// </remarks>
internal sealed class FlyleafCameraPlayer : ICameraPlayer
{
    /// <summary>
    /// How long a seek waits for Flyleaf to report the target frame before returning anyway.
    /// A real seek completes within tens of milliseconds; the cap only keeps a seek that Flyleaf silently drops from stalling the caller.
    /// </summary>
    private static readonly TimeSpan SeekCompletionTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Fallback frame rate for the backward-step seek when the open stream doesn't report one.
    /// </summary>
    private const double FallbackStepFps = 30.0;

    /// <summary>
    /// Safety factor applied to the backward-step target so PTS rounding can't make the accurate seek land back on the frame currently displayed.
    /// Accurate seeks present the frame at or before the target, so overshooting slightly into the previous frame is what we want.
    /// </summary>
    private const double BackwardStepPtsGuard = 1.1;

    /// <summary>
    /// Backward-step distances in frames, tried in order until the position moves.
    /// Only the first normally runs; the wider ones cross gaps where the camera dropped frames.
    /// </summary>
    private static readonly double[] BackwardStepAttempts = [BackwardStepPtsGuard, BackwardStepPtsGuard + 1, BackwardStepPtsGuard + 3];

    /// <summary>
    /// Serializes Stop across every camera.
    /// Stop resets the player's renderer, and the players share one D3D device, so two resets at once crash the process inside the swap chain release.
    /// </summary>
    private static readonly SemaphoreSlim RendererResetGate = new(1, 1);

    /// <summary>
    /// How long a video decoder thread gets to finish on its own before <see cref="WakeStrandedDecoder"/> treats it as stranded.
    /// A thread on its way out exits within milliseconds; a stranded one waits forever.
    /// </summary>
    private static readonly TimeSpan StrandedDecoderGrace = TimeSpan.FromMilliseconds(100);

    private readonly FlyleafHost _host;
    private readonly Player _player;
    private readonly PlaybackSpeedGate _speedGate;
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private TaskCompletionSource<bool> _pendingSeek;
    private volatile bool _isDisposed;
    private volatile bool _isOpen;

    // True from an open attempt until the next close; a player that never loaded anything has nothing to stop, and stopping it would still pay for a renderer reset.
    private volatile bool _hasMedia;

    // Bumped on every open and close.
    // Events captured under an older generation belong to media that is gone, so they are dropped instead of reaching the controller.
    private int _mediaGeneration;

    public FlyleafCameraPlayer(FlyleafHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _dispatcher = host.Dispatcher;
        _player = new Player(CreateConfig());
        _speedGate = new PlaybackSpeedGate(() => _player.IsPlaying, speed => _player.Speed = speed);

        // All shortcuts are app-wide and act on every camera at once; Flyleaf's default bindings (space, arrows, …) would pause/seek only the player whose surface has focus.
        // Must run AFTER the Player ctor: KeysConfig.SetPlayer force-loads the defaults into any empty binding list, so clearing the config up front is undone.
        _player.Config.Player.KeyBindings.RemoveAll();

        _host.Player = _player;

        _player.PlaybackStopped += OnPlaybackStopped;
        _player.PropertyChanged += OnPropertyChanged;
        _player.SeekCompleted += OnSeekCompleted;
    }

    public event EventHandler Ended;
    public event EventHandler<CameraPlaybackFailedEventArgs> Failed;
    public event EventHandler<CameraPositionChangedEventArgs> PositionChanged;

    public bool IsOpen => _isOpen;

    public bool IsEnded => _isOpen && _player.Status == Status.Ended;

    public TimeSpan Position => TimeSpan.FromTicks(_player.CurTime);

    public double Speed
    {
        get => _speedGate.ChosenSpeed;
        set
        {
            if (value > 0)
            {
                _speedGate.ChosenSpeed = value;
                if (_player.IsPlaying)
                    SetReadAhead(value);
            }
        }
    }

    // Seek previews discard their buffers on the next drag update.
    // While playing, keep roughly two seconds of wall time available, up to Flyleaf's original limit.
    private void SetReadAhead(double speed = 0)
    {
        var seconds = speed == 0 ? 0.5 : Math.Clamp(2 * speed, 2, 30);
        _player.Config.Demuxer.BufferDuration = TimeSpan.FromSeconds(seconds).Ticks;
    }

    public async Task<bool> OpenAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ThrowIfDisposed();

        Interlocked.Increment(ref _mediaGeneration);
        _isOpen = false;
        _hasMedia = true;

        try
        {
            SetReadAhead();
            var result = await RunCommandAsync(() => _player.Open(
                path,
                defaultPlaylistItem: true,
                defaultVideo: true,
                defaultAudio: false,
                defaultSubtitles: false,
                forceSubtitles: false));

            if (result is null || !result.Success)
            {
                Log.Warning("Flyleaf failed to open media. File={File}; Error={Error}", path, result?.Error);
                return false;
            }

            _isOpen = true;
            return true;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            Log.Warning(ex, "Flyleaf threw while opening media. File={File}", path);
            return false;
        }
    }

    public Task PlayAsync() => RunCommandAsync(() =>
    {
        if (_isOpen)
        {
            WakeStrandedDecoder();
            _speedGate.Play(_player.Play);
            SetReadAhead(Speed);
        }
    });

    public Task PauseAsync() => RunCommandAsync(() =>
    {
        if (_isOpen)
        {
            _player.Pause();
            SetReadAhead();
        }
    });

    public async Task PrepareForReplacementAsync()
    {
        if (!_isOpen)
        {
            await CloseAsync();
            return;
        }

        // Flyleaf Open already tears down the previous decoder and clears its surface.
        // Stop would also reset the shared renderer, serializing all six cameras on every switch.
        _isOpen = false;
        Interlocked.Increment(ref _mediaGeneration);
        await RunCommandAsync(() =>
        {
            if (_player.IsPlaying)
                _player.Pause();
            WakeStrandedDecoder();
        });
    }

    public async Task CloseAsync()
    {
        if (_isDisposed || !_hasMedia)
        {
            return;
        }

        Interlocked.Increment(ref _mediaGeneration);
        _isOpen = false;
        _hasMedia = false;

        await RendererResetGate.WaitAsync();
        try
        {
            await RunCommandAsync(() =>
            {
                // Stop leaves a stranded decoder thread waiting, which would then come back to life inside the next clip.
                WakeStrandedDecoder();
                _player.Stop();
            });
        }
        finally
        {
            RendererResetGate.Release();
        }
    }

    public async Task SeekOnOpenAsync(TimeSpan position)
    {
        ThrowIfDisposed();
        await _commandGate.WaitAsync();
        try
        {
            if (!_isOpen || !_player.CanPlay)
                return;

            _speedGate.BeforePausedDecode();
            if (!await Task.Run(() => TryPositionOnOpen(position)))
                await SeekCoreAsync(position, accurate: true);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private bool TryPositionOnOpen(TimeSpan position)
    {
        // Only a freshly opened player has no active play or seek worker competing for the decoder.
        // Seek backward to a nearby keyframe and let Flyleaf discard frames before the target without rendering them.
        var decoder = _player.decoder;
        var ms = (long)position.TotalMilliseconds;
        if (ms <= 1000 || _player.IsPlaying)
            return false;

        try
        {
            decoder.PauseDecoders();
            if (decoder.Seek(ms - 100, forward: false, seekInQueue: false) < 0)
                return false;

            decoder.GetVideoFrame(ms * TimeSpan.TicksPerMillisecond);
            if (_player.Renderer.Frames.IsEmpty)
                return false;

            _player.ShowFrameNext();
            _player.VideoDemuxer.Start();
            decoder.PauseOnQueueFull();
            return (Position - position).Duration() <= TimeSpan.FromMilliseconds(50);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Falling back to a full seek on open");
            return false;
        }
        finally
        {
            decoder.OpenedPlugin?.OnBufferingCompleted();
        }
    }

    public async Task SeekAsync(TimeSpan position, bool accurate = true)
    {
        ThrowIfDisposed();

        await _commandGate.WaitAsync();
        try
        {
            await SeekCoreAsync(position, accurate);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task StepFrameAsync(bool forward)
    {
        ThrowIfDisposed();

        await _commandGate.WaitAsync();
        try
        {
            if (!_isOpen)
            {
                return;
            }

            // At fast speeds a forward step would otherwise skip the frames Flyleaf thins out of fast playback.
            _speedGate.BeforePausedDecode();

            if (forward)
            {
                await Task.Run(_player.ShowFrameNext);
                return;
            }

            // Do NOT "simplify" this back to Flyleaf's ShowFramePrev.
            // On our ffconcat (FFmpeg concat demuxer) playlists it is a silent no-op on footage with no audio track, which is the footage this app opens.
            // A quick test on a sample file that does carry audio will suggest this workaround is unnecessary; it is not.
            // Backward stepping is therefore a small accurate seek: one frame duration back, padded by a PTS-rounding guard so the seek presents the previous frame rather than re-presenting the current one.
            var fps = _player.Video?.FPS ?? 0;
            if (fps <= 0 || double.IsNaN(fps))
            {
                fps = FallbackStepFps;
            }

            var frameTicks = (long)(TimeSpan.TicksPerSecond / fps);
            var startTicks = _player.CurTime;

            // An accurate seek presents the first frame no earlier than half a frame before the target.
            // Where the camera dropped a frame, the gap is wider than one frame, so the one-frame step lands back on the current frame; widen the step until the position actually moves.
            foreach (var framesBack in BackwardStepAttempts)
            {
                var targetTicks = Math.Max(0, startTicks - (long)(framesBack * frameTicks));
                await SeekCoreAsync(TimeSpan.FromTicks(targetTicks), accurate: true);

                if (_player.CurTime < startTicks || targetTicks == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        Interlocked.Increment(ref _mediaGeneration);
        _isOpen = false;
        _player.PlaybackStopped -= OnPlaybackStopped;
        _player.PropertyChanged -= OnPropertyChanged;
        _player.SeekCompleted -= OnSeekCompleted;
        _pendingSeek?.TrySetResult(false);
        _host.Player = null;
        _player.Dispose();
    }

    /// <summary>
    /// Audio is disabled on every camera, so a clip that carries an audio track is opened video-only.
    /// Dashcam recordings have no audio, the app exposes no volume or mute control, and four to six players sharing one timeline would each render their own copy of any track that did turn up.
    /// It also keeps the app clear of FlyleafLib 3.11's audio filter graph, which has two defects this app would otherwise have to work around: under LoadProfile.Main the audio decoder's static constructor dies on the missing avfilter and drops that camera to roughly an eighth of real-time playback, and a speed change overlapping a seek wedges the seek thread inside avfilter_graph_free and freezes the UI thread behind it.
    /// Turning audio back on means dealing with both again, and moving FlyleafRuntime to LoadProfile.Filters at the same time.
    /// Trimmed exports are unaffected: ClipExporter stream-copies whatever the source holds, audio included.
    /// </summary>
    private static Config CreateConfig()
    {
        var config = new Config
        {
            Player =
            {
                AutoPlay = false,
                MinBufferDuration = TimeSpan.FromMilliseconds(100).Ticks,
                SeekAccurate = true,

                // The default only publishes CurTime when the whole second changes, so the seek bar stepped once a second and end-of-clip checks worked from a position up to a second stale.
                // The engine's refresh tick publishes every player's time in one batched UI update instead.
                UICurTime = UIRefreshType.PerUIRefreshInterval,
            },
            Video =
            {
                BackColor = Colors.Black,
            },
            Audio =
            {
                Enabled = false,
            },
            Subtitles =
            {
                Enabled = false,
            },
            Data =
            {
                Enabled = false,
            },
        };

        // Clip playlists are ffconcat files with absolute paths; "safe=0" tells FFmpeg's concat demuxer to allow them (it refuses absolute/outside-directory paths by default).
        config.Demuxer.FormatOpt["safe"] = "0";

        // Every seek force-interrupts the demuxer's in-flight read.
        // When that read is the concat demuxer opening the next chunk file, FFmpeg is left holding a half-initialized input and the next av_seek_frame dereferences it and kills the process with an access violation.
        // A scrub stress run crashed 3 times in 8 with interrupts on and 0 in 12 with them off, and a single-file clip never crashed either way.
        // Interrupts only help cut short slow network reads; every input here is a local file.
        config.Demuxer.AllowReadInterrupts = false;

        return config;
    }

    private async Task<T> RunCommandAsync<T>(Func<T> command)
    {
        ThrowIfDisposed();

        await _commandGate.WaitAsync();
        try
        {
            return await Task.Run(command);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task RunCommandAsync(Action command)
    {
        ThrowIfDisposed();

        await _commandGate.WaitAsync();
        try
        {
            await Task.Run(command);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    // Callers hold the command gate, so at most one seek is pending per player.
    private async Task SeekCoreAsync(TimeSpan position, bool accurate)
    {
        if (!_isOpen || !_player.CanPlay)
        {
            return;
        }

        var milliseconds = (int)Math.Clamp(position.TotalMilliseconds, 0, int.MaxValue);

        // A seek issued while playing is executed by Flyleaf's play thread, which never raises SeekCompleted, so there is nothing to wait for.
        // The controller pauses before seeking, so this is only a fallback.
        var awaitCompletion = _player.Status != Status.Playing;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (awaitCompletion)
        {
            // A paused seek decodes on Flyleaf's seek thread, and at fast speeds it would see only the frames fast playback keeps.
            _speedGate.BeforePausedDecode();
            _pendingSeek = completion;
        }

        try
        {
            if (accurate)
            {
                _player.SeekAccurate(milliseconds);
            }
            else
            {
                _player.Seek(milliseconds, forward: false);
            }

            if (awaitCompletion)
            {
                await completion.Task.WaitAsync(SeekCompletionTimeout);
            }
        }
        catch (TimeoutException)
        {
            Log.Debug("Seek did not report completion in time. Target={Target}; Status={Status}", position, _player.Status);
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingSeek, null, completion);
        }
    }

    /// <summary>
    /// Wakes a video decoder thread that Flyleaf has left waiting behind a finished status, the frozen-camera state that <see cref="PlaybackSpeedGate"/> keeps seeks out of.
    /// This is the safety net for any other way a paused decode might run out of frames.
    /// </summary>
    /// <remarks>
    /// A paused seek decodes on Flyleaf's seek thread while the decoder thread waits to be resumed.
    /// When that decode runs out of frames, Flyleaf marks the decoder Ended (a later flush turns it into Stopped) without stopping the waiting thread.
    /// From then on Start sees a live thread and leaves it alone, and Stop sees a finished decoder and does nothing, so the camera stays frozen on every clip until the app restarts.
    /// A decoder thread that still claims to be finished but is alive after <see cref="StrandedDecoderGrace"/> can only be that waiting thread.
    /// Marking it paused again tells Flyleaf the truth: Start then resumes it and Stop ends it, as they would for any paused decoder.
    /// </remarks>
    private void WakeStrandedDecoder()
    {
        var decoder = _player.VideoDecoder;
        if (!LooksStranded(decoder))
        {
            return;
        }

        Thread.Sleep(StrandedDecoderGrace);
        if (!LooksStranded(decoder))
        {
            return;
        }

        Log.Warning("Waking a video decoder thread Flyleaf left waiting. DecoderStatus={DecoderStatus}; Position={Position}", decoder.Status, Position);
        decoder.Status = DecoderStatus.Paused;
    }

    // IsRunning means the decoder thread is alive and not paused.
    private static bool LooksStranded(VideoDecoder decoder) =>
        decoder is { IsRunning: true, Status: DecoderStatus.Ended or DecoderStatus.Stopped };

    private void OnSeekCompleted(object sender, int milliseconds)
    {
        // Flyleaf raises -1 for an intermediate or failed step; only a real landing position ends the wait.
        if (milliseconds >= 0)
        {
            _pendingSeek?.TrySetResult(true);
        }
    }

    private void OnPlaybackStopped(object sender, PlaybackStoppedArgs e)
    {
        // Raised on Flyleaf's play thread; capture what happened now and let the UI thread decide whether it still matters.
        var generation = Volatile.Read(ref _mediaGeneration);
        var error = e.Error;
        var ended = _player.Status == Status.Ended;

        PostIfCurrent(generation, () =>
        {
            if (!string.IsNullOrWhiteSpace(error))
            {
                _isOpen = false;
                Failed?.Invoke(this, new CameraPlaybackFailedEventArgs(new InvalidOperationException(error)));
            }
            else if (ended)
            {
                // Reaching end-of-stream does NOT close the media: Flyleaf keeps the demuxer open at EOF, so playback can still be replayed, scrubbed, or frame-stepped from the parked end position.
                Ended?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    private void OnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Player.CurTime))
            return;

        var generation = Volatile.Read(ref _mediaGeneration);
        PostIfCurrent(generation, () =>
            PositionChanged?.Invoke(this, new CameraPositionChangedEventArgs(TimeSpan.FromTicks(_player.CurTime))));
    }

    private void PostIfCurrent(int generation, Action action)
    {
        void RunIfCurrent()
        {
            if (!_isDisposed && generation == Volatile.Read(ref _mediaGeneration))
            {
                action();
            }
        }

        if (_dispatcher.CheckAccess())
        {
            RunIfCurrent();
        }
        else
        {
            _dispatcher.BeginInvoke(RunIfCurrent);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }
}
