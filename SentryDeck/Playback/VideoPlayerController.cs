using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using FlyleafLib.Controls.WPF;
using Serilog;

namespace SentryDeck;

/// <summary>
/// Coordinates the camera players, playing each camera's chunk sequence as a single continuous ffconcat playlist so clip playback never stalls at chunk boundaries.
/// </summary>
/// <remarks>
/// The controller belongs to one thread (the UI thread in the app), and the players raise their events on it, so state is only ever touched from there.
/// Anything that talks to the players runs as a serialized operation, so a seek never interleaves with a clip change or a recovery, and events that arrive mid-operation queue behind it.
/// Every opened clip is a <see cref="Session"/>; replacing or stopping it cancels its token, and queued work for a session that is no longer current does nothing.
/// Cameras stay in lockstep because every reposition pauses all players, seeks them all to the same instant, and only then resumes them together.
/// Each player still runs its own clock while playing, so fast playback can pull them apart; they are lined up again whenever playback pauses or reaches the end (see <see cref="LineUpCamerasAsync"/>).
/// </remarks>
public sealed partial class VideoPlayerController : ObservableObject, IDisposable
{
    /// <summary>
    /// How far short of <see cref="Duration"/> the front player can stop before that counts as a premature stop (a corrupt or truncated chunk) rather than the real end of the clip.
    /// Probed chunk durations are exact, so a genuine end lands within about a frame of Duration.
    /// </summary>
    private static readonly TimeSpan PrematureEndTolerance = TimeSpan.FromSeconds(3);

    private const int MaxRecoveryAttemptsPerClip = 3;

    /// <summary>
    /// Shown when a clip's files carry Tesla's 2026.20+ dashcam encryption instead of plain MP4s.
    /// </summary>
    internal const string EncryptedClipMessage =
        "This clip appears to be encrypted. To play it here, put the USB drive back in the vehicle that recorded it. In Park, open Dashcam, select the clip and tap the padlock to decrypt it. Reconnect the drive to this PC and rescan the folder. You can also view the clip at dashcam.tesla.com.";

    /// <summary>
    /// How far before a clip's event moment a freshly opened clip starts playing, so the approach to the incident is visible instead of dropping the viewer straight onto the trigger frame.
    /// Mirrors the in-car player, which since Tesla's 2024 Holiday Update opens each recording at the event rather than at the top of the buffer.
    /// </summary>
    private static readonly TimeSpan EventLeadIn = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How far a paused side camera may sit from the front before pausing or resuming realigns it.
    /// Pausing stops each camera's play thread independently, so they park a frame or two apart; anything beyond that means a camera fell behind and would stay behind.
    /// </summary>
    private static readonly TimeSpan PausedAlignmentTolerance = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How far a side camera may sit from the front after a forward frame step before it is reseeked onto the front's frame.
    /// About one and a half frames at Tesla's 36 fps: a single-frame difference is just two cameras' clocks straddling a frame, anything more is a camera that skipped.
    /// </summary>
    private static readonly TimeSpan StepAlignmentTolerance = TimeSpan.FromMilliseconds(42);

    /// <summary>
    /// A play request this close to the end restarts the clip, so pressing play on a finished clip replays it.
    /// </summary>
    private static readonly TimeSpan ReplayFromEndWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How far before the end of a camera's own footage its seeks stop.
    /// An accurate Flyleaf seek past a stream's last frame finds no frame to show and leaves that camera's decoder thread parked for good, so the camera stays frozen on every clip until the app restarts.
    /// Tesla files show their last frame up to about 60 ms before the duration they record (the final sample falls outside the file's edit list), so one frame of margin is not enough.
    /// A tenth of a second clears every file measured with room to spare, and stays well inside <see cref="ReplayFromEndWindow"/> so play still replays a clip sent to its end.
    /// That only holds for a seek that decodes every frame, which is why the Flyleaf player seeks at real time even when playback is fast (see <see cref="PlaybackSpeedGate"/>).
    /// </summary>
    internal static readonly TimeSpan EndSeekMargin = TimeSpan.FromMilliseconds(100);

    private readonly string _preferredCamera;
    private string _primaryCamera;
    private ICameraPlayer _primaryPlayer;
    private readonly IReadOnlyDictionary<string, ICameraPlayer> _players;
    private readonly IClipMediaSourceBuilder _mediaSourceBuilder;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private Session _session;
    private QueuedSeek _queuedSeek;
    private QueuedSeek _runningSeek;
    private bool _isScrubbing;
    private bool _resumeAfterScrub;
    private bool _isDisposed;
    private (CamClip Clip, TimeSpan Position, bool Play)? _requestedStart;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPlayPause))]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private TimeSpan _position;

    [ObservableProperty]
    private TimeSpan _duration;

    [ObservableProperty]
    private string _errorMessage;

    [ObservableProperty]
    private double _playbackSpeed = 1.0;

    [ObservableProperty]
    private bool _isMediaOpen;

    /// <param name="players">Camera players keyed by camera name.
    /// Every present camera is played; the clip decides which are actually opened.</param>
    /// <param name="primaryCamera">The preferred clock for playback and recovery when the footage is available.</param>
    /// <param name="mediaSourceBuilder">Builds each clip's playlists; defaults to the ffconcat builder.</param>
    public VideoPlayerController(
        IReadOnlyDictionary<string, ICameraPlayer> players,
        string primaryCamera,
        IClipMediaSourceBuilder mediaSourceBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(players);
        ArgumentException.ThrowIfNullOrEmpty(primaryCamera);

        if (players.Count == 0)
        {
            throw new ArgumentException("At least one camera player is required.", nameof(players));
        }

        if (!players.TryGetValue(primaryCamera, out var primaryPlayer) || primaryPlayer is null)
        {
            throw new ArgumentException($"The primary camera '{primaryCamera}' has no player.", nameof(primaryCamera));
        }

        _preferredCamera = primaryCamera;
        _primaryCamera = primaryCamera;
        _primaryPlayer = primaryPlayer;
        _players = players;
        _mediaSourceBuilder = mediaSourceBuilder ?? new FfconcatMediaSourceBuilder { OpenSingleFilesDirectly = true };

        Playlist = new ClipPlaylist();
        Playlist.CurrentClipChanged += OnCurrentClipChanged;
        Playlist.PlaylistChanged += OnPlaylistChanged;

        foreach (var player in _players.Values)
        {
            player.Ended += OnPlayerEnded;
            player.Failed += OnPlayerFailed;
            player.PositionChanged += OnPositionChanged;
        }
    }

    /// <summary>
    /// Creates the app's Flyleaf-backed playback controller from one surface per camera.
    /// The primary camera (front when present) drives the timeline; playback is video-only on every camera.
    /// </summary>
    public static VideoPlayerController Create(IReadOnlyList<(string Camera, FlyleafHost Host)> cameras)
    {
        ArgumentNullException.ThrowIfNull(cameras);

        if (cameras.Count == 0)
        {
            throw new ArgumentException("At least one camera is required.", nameof(cameras));
        }

        var primaryCamera = cameras.Any(camera => camera.Camera == CameraNames.Front)
            ? CameraNames.Front
            : cameras[0].Camera;

        var players = cameras.ToDictionary(
            camera => camera.Camera,
            camera => (ICameraPlayer)new FlyleafCameraPlayer(camera.Host));

        return new VideoPlayerController(players, primaryCamera);
    }

    public ClipPlaylist Playlist { get; }

    public CamClip CurrentClip => Playlist.CurrentClip;

    /// <summary>
    /// The media source backing the currently opened clip, or null when nothing is open.
    /// Exposed so callers can map wall-clock instants (e.g. event timestamps) onto the actual playing media time via <see cref="ClipMediaSource.ToMediaTime"/> and read <see cref="ClipMediaSource.GapPositions"/>, rather than re-deriving a timeline estimate of their own.
    /// </summary>
    public ClipMediaSource OpenedMediaSource => _session is { IsOpen: true } session ? session.Source : null;

    internal IEnumerable<string> OpenCameras => _session?.OpenCameras ?? [];

    /// <summary>
    /// The clip <see cref="OpenedMediaSource"/> belongs to, or null when nothing is open; it changes along with <see cref="OpenedMediaSource"/>.
    /// Next and Previous move <see cref="CurrentClip"/> at once, and the previous clip's media stays open until the new clip starts opening, so the two can briefly disagree.
    /// </summary>
    public CamClip OpenedClip => _session is { IsOpen: true } session ? session.Clip : null;

    public bool CanPlayPause => CurrentClip is not null && !IsLoading;

    public bool CanGoNext => Playlist.HasNext;

    public bool CanGoPrevious => Playlist.HasPrevious;

    private bool IsSessionOpen => _session is { IsOpen: true };

    public Task PlayAsync()
    {
        var clip = CurrentClip;
        if (clip is null)
            return Task.CompletedTask;

        if (_session?.Clip == clip && _session.IsOpen)
        {
            return RunOperationAsync(_session, "Playback error", ResumeCoreAsync);
        }

        // The clip is still opening and plays as soon as it's ready; restarting the open would only throw that work away.
        if (_session?.Clip == clip && IsLoading)
        {
            return Task.CompletedTask;
        }

        // Nothing usable is open for this clip (stopped, or the open failed), so start it from scratch.
        return OpenClipAsync(clip);
    }

    public Task PauseAsync() => RunOperationAsync(_session, "Playback error", async _ =>
    {
        if (_session is not null)
            _session.CheckAlignmentAt = null;

        // A scrub already holds the players paused, and its release seek lines them up.
        var wasPlaying = IsPlaying && !_isScrubbing;
        _resumeAfterScrub = false;
        await ForEachOpenPlayerAsync(player => player.PauseAsync());
        IsPlaying = false;

        if (wasPlaying)
        {
            await LineUpPausedCamerasAsync();
        }

        Log.Debug("Paused playback. ClipName={ClipName}; Position={Position}", CurrentClip?.Name, Position);
    });

    public Task TogglePlayPauseAsync() => IsPlaying ? PauseAsync() : PlayAsync();

    public async Task StopAsync()
    {
        var session = _session;
        _session = null;
        session?.Cancel();

        await RunOperationAsync(null, "Playback error", async _ =>
        {
            Log.Debug("Stopping playback. ClipName={ClipName}; Position={Position}", CurrentClip?.Name, Position);
            await ClosePlayersAsync();
            ResetPlaybackState();
            IsLoading = false;
        });
    }

    /// <summary>
    /// Seeks every camera to <paramref name="position"/>, landing exactly on the frame at that time.
    /// Playback resumes afterwards if it was running.
    /// </summary>
    public Task SeekAsync(TimeSpan position) => QueueSeek(position, accurate: true);

    /// <summary>
    /// Seeks relative to where playback is headed: a seek still waiting to run or still landing counts as the starting point, so holding an arrow key moves five seconds per press instead of collapsing onto the stale on-screen position.
    /// </summary>
    public Task SeekByAsync(TimeSpan offset)
    {
        var origin = PendingSeekOf(_queuedSeek) ?? PendingSeekOf(_runningSeek) ?? Position;
        return QueueSeek(Clamp(origin + offset, TimeSpan.Zero, Duration), accurate: true);
    }

    /// <summary>
    /// Where <paramref name="seek"/> is headed, when it belongs to the open clip.
    /// </summary>
    private TimeSpan? PendingSeekOf(QueuedSeek seek) =>
        seek is not null && ReferenceEquals(seek.Session, _session) ? seek.Target : null;

    /// <summary>
    /// Like <see cref="SeekAsync"/> but jumps to the nearest keyframe, which is far cheaper.
    /// Intended to be called repeatedly while the seek bar thumb is being dragged, so the video keeps up in near-real-time.
    /// </summary>
    public Task ScrubSeekAsync(TimeSpan position) => QueueSeek(position, accurate: false);

    /// <summary>
    /// Starts a scrub gesture: playback is held paused until <see cref="EndScrubAsync"/> so each scrub seek is one cheap paused seek rather than a pause, seek, and resume.
    /// </summary>
    public Task BeginScrubAsync() => RunOperationAsync(_session, "Seek error", async _ =>
    {
        _isScrubbing = true;
        _resumeAfterScrub = IsPlaying;
        if (IsPlaying)
        {
            await ForEachOpenPlayerAsync(player => player.PauseAsync());
        }
    });

    /// <summary>
    /// Ends a scrub gesture with an accurate seek to the release point, then resumes playback if it was running when the gesture began.
    /// </summary>
    public Task EndScrubAsync(TimeSpan position) => RunOperationAsync(_session, "Seek error", async _ =>
    {
        // Still in scrub mode here, so the release seek lands on the already-paused players without another pause.
        var resume = _isScrubbing && _resumeAfterScrub && IsPlaying;
        await RepositionAsync(position, accurate: true);
        _isScrubbing = false;
        _resumeAfterScrub = false;

        if (resume)
        {
            await PlayAllAsync();
        }
    });

    /// <summary>
    /// Steps one frame forward or backward, for frame-by-frame incident review.
    /// Stepping only makes sense paused, so playback is paused first.
    /// </summary>
    /// <remarks>
    /// The front steps and the side cameras follow its clock.
    /// Letting every camera step on its own drifted them apart, because each camera drops frames in different places: ten steps left the rear a third of a second off the front.
    /// Stepping forward is cheap, so side cameras step too and are only reseeked when they've slipped; a backward step is a seek anyway, so they seek straight to the front's new frame.
    /// </remarks>
    public Task StepFrameAsync(bool forward) => RunOperationAsync(_session, "Frame step error", async _ =>
    {
        if (!IsSessionOpen)
            return;

        if (IsPlaying)
        {
            await ForEachOpenPlayerAsync(player => player.PauseAsync());
            IsPlaying = false;

            // Stepping on from wherever fast playback left each camera would keep them apart, so they start the step from one frame.
            await LineUpPausedCamerasAsync();
        }

        _resumeAfterScrub = false;

        if (forward)
        {
            await ForEachOpenPlayerAsync(player => player.StepFrameAsync(forward: true));
        }
        else
        {
            await _primaryPlayer.StepFrameAsync(forward: false);
        }

        var anchor = _primaryPlayer.Position;
        await Task.WhenAll(SecondaryPlayers()
            .Where(player => !forward || !IsAlignedWith(player, anchor, StepAlignmentTolerance))
            .Select(player => player.SeekAsync(SeekTargetFor(player, anchor))));

        Position = Clamp(anchor, TimeSpan.Zero, Duration);
    });

    private IEnumerable<ICameraPlayer> SecondaryPlayers() =>
        _players.Values.Where(player => !ReferenceEquals(player, _primaryPlayer) && player.IsOpen).ToList();

    public Task NextAsync()
    {
        Playlist.MoveNext();
        return Task.CompletedTask;
    }

    public Task PreviousAsync()
    {
        Playlist.MovePrevious();
        return Task.CompletedTask;
    }

    public Task GoToClipAsync(CamClip clip)
    {
        Playlist.MoveTo(clip);
        return Task.CompletedTask;
    }

    public Task GoToClipAsync(int index)
    {
        Playlist.MoveTo(index);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Like <see cref="GoToClipAsync(CamClip)"/>, but the clip opens at <paramref name="startPosition"/>, playing or paused, instead of just before its event.
    /// A clip read from disk again keeps the viewer's place this way, without first playing on from its event.
    /// </summary>
    public Task GoToClipAsync(CamClip clip, TimeSpan startPosition, bool play)
    {
        // Moving to the clip starts its open before returning, so only that open sees the request.
        _requestedStart = (clip, startPosition, play);
        try
        {
            Playlist.MoveTo(clip);
        }
        finally
        {
            _requestedStart = null;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens <paramref name="clip"/> again at <paramref name="position"/>, after <see cref="StopAsync"/> closed it to release its files for something that then didn't happen.
    /// A plain open starts at the event instead, which would lose the user's place.
    /// Does nothing once anything has been opened since the stop, so a late call can't take the player back from what the user moved on to.
    /// </summary>
    public Task ReopenAsync(CamClip clip, TimeSpan position, bool play)
    {
        if (_session is not null || clip is null || !ReferenceEquals(CurrentClip, clip))
            return Task.CompletedTask;

        return OpenClipAsync(clip, position, play);
    }

    public async Task LoadClipsAsync(IEnumerable<CamClip> clips)
    {
        await StopAsync();
        Playlist.SetClips(clips);
    }

    public void LoadClips(IEnumerable<CamClip> clips)
    {
        Playlist.SetClips(clips);
    }

    /// <summary>
    /// Drops a single clip from the playlist so Next/Previous navigation stays aligned with a trimmed clip list (e.g. after the user deletes a clip).
    /// Does not touch what's playing; when the removed clip is the current one the caller is responsible for having stopped it.
    /// </summary>
    public void RemoveClip(CamClip clip) => Playlist.RemoveClip(clip);

    /// <summary>
    /// Completes once every operation queued so far has finished, including work queued by player events.
    /// Lets tests await the outcome of a clip change or an end-of-stream instead of polling for it.
    /// </summary>
    internal Task WhenIdleAsync() => RunOperationAsync(null, "Playback error", _ => Task.CompletedTask);

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _session?.Cancel();
        _session = null;

        Playlist.CurrentClipChanged -= OnCurrentClipChanged;
        Playlist.PlaylistChanged -= OnPlaylistChanged;

        foreach (var player in _players.Values)
        {
            player.Ended -= OnPlayerEnded;
            player.Failed -= OnPlayerFailed;
            player.PositionChanged -= OnPositionChanged;

            try
            {
                player.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to dispose a camera player");
            }
        }
    }

    private async Task OpenClipAsync(CamClip clip, TimeSpan? startPosition = null, bool play = true)
    {
        _session?.Cancel();
        var session = new Session(clip);
        _session = session;
        _isScrubbing = false;
        _resumeAfterScrub = false;

        ErrorMessage = null;
        IsLoading = true;

        await RunOperationAsync(session, "Playback error", async token =>
        {
            try
            {
                await OpenClipCoreAsync(session, startPosition, play, token);
            }
            finally
            {
                if (ReferenceEquals(_session, session))
                {
                    IsLoading = false;
                }
            }
        });
    }

    private async Task OpenClipCoreAsync(Session session, TimeSpan? startPosition, bool play, CancellationToken token)
    {
        var clip = session.Clip;

        if (clip.Chunks.Count == 0)
        {
            await ClosePlayersAsync();
            ResetPlaybackState();
            Log.Warning("Clip has no playable chunks. ClipName={ClipName}; ClipPath={ClipPath}", clip.Name, clip.FullPath);
            ErrorMessage = "No playable footage found.";
            return;
        }

        ResetPlaybackState();
        try
        {
            // Build on disk while the previous cameras pause, but never open until every camera is ready.
            var prepare = ClosePlayersAsync(replacing: true);
            var build = Task.Run(() => _mediaSourceBuilder.Build(clip, null, token), token);
            await Task.WhenAll(prepare, build);
            token.ThrowIfCancellationRequested();
            var mediaSource = await build;

            Log.Information(
                "Starting clip playback. ClipName={ClipName}; ClipPath={ClipPath}; ChunkCount={ChunkCount}; Duration={Duration}",
                clip.Name,
                clip.FullPath,
                clip.Chunks.Count,
                mediaSource.Duration);

            await OpenSourceAsync(session, mediaSource, startPosition ?? ResolveEventStartPosition(clip, mediaSource), play, token);
        }
        finally
        {
            // A missing camera, failed probe or superseded selection must release the previous file handles.
            await ClosePlayersAsync(onlyUnused: session.IsOpen);
        }
    }

    /// <summary>
    /// Opens every camera on <paramref name="mediaSource"/>, positions them all at <paramref name="startPosition"/> while paused, and then starts them together.
    /// Shared by the first open of a clip and by corrupt-chunk recovery, which reopens a rebuilt source.
    /// </summary>
    private async Task OpenSourceAsync(Session session, ClipMediaSource mediaSource, TimeSpan startPosition, bool play, CancellationToken token)
    {
        var clip = session.Clip;
        session.IsOpen = false;
        session.Source = null;
        OnPropertyChanged(nameof(OpenedMediaSource));
        IsMediaOpen = false;

        // The builder may have dropped unreadable chunks on its own; fold those into the exclusion set so position-to-chunk mapping during recovery stays aligned with the shrunken timeline.
        session.ExcludedChunks.UnionWith(mediaSource.AutoExcludedChunkIndices);
        if (mediaSource.AutoExcludedChunkIndices.Count > 0)
        {
            Log.Warning(
                "Builder auto-excluded unreadable chunks. ClipName={ClipName}; AutoExcludedChunkIndices={AutoExcludedChunkIndices}",
                clip.Name,
                mediaSource.AutoExcludedChunkIndices);
        }

        _primaryCamera = _preferredCamera == CameraNames.Front ? mediaSource.ReferenceCamera : _preferredCamera;
        if (!_players.ContainsKey(_primaryCamera))
            _primaryCamera = _preferredCamera;
        _primaryPlayer = _players[_primaryCamera];
        if (!mediaSource.CameraPlaylistPaths.Keys.Any(_players.ContainsKey))
        {
            // A fully encrypted clip lands here too: the builder finds no readable moov in any file and excludes every chunk.
            // Telling these apart means opening the clip's files, which can stall on a slow or disconnected drive, so it runs off the UI thread like the build.
            var reason = await Task.Run(
                () => EncryptedClipDetector.LooksEncrypted(clip) ? EncryptedClipMessage : DescribeUnplayablePrimary(clip),
                token);
            token.ThrowIfCancellationRequested();
            ErrorMessage = reason;

            Log.Warning(
                "Cannot open clip because no camera has readable footage. PrimaryCamera={PrimaryCamera}; ClipName={ClipName}; Cameras={Cameras}; Reason={Reason}",
                _primaryCamera,
                clip.Name,
                mediaSource.CameraPlaylistPaths.Keys.Order().ToArray(),
                ErrorMessage);
            return;
        }

        // A first open finds every player already closed; a recovery reopen still has the failed media loaded.
        if (_players.Values.Any(player => player.IsOpen))
        {
            await ClosePlayersAsync();
            token.ThrowIfCancellationRequested();
        }

        Duration = mediaSource.Duration;
        session.SeekLimits = _players.ToDictionary(
            pair => pair.Value,
            pair => Clamp(mediaSource.DurationOf(pair.Key) - EndSeekMargin, TimeSpan.Zero, Duration));

        var opens = _players.Select(async pair => (pair.Key, Opened: await OpenCameraAsync(pair.Key, pair.Value, mediaSource))).ToList();
        var results = await Task.WhenAll(opens);
        token.ThrowIfCancellationRequested();

        var opened = results.Where(result => result.Opened).Select(result => result.Key).ToHashSet();
        if (opened.Count == 0)
        {
            ErrorMessage = $"Failed to open {CameraNames.DisplayName(_primaryCamera)} camera video.";
            return;
        }

        if (!opened.Contains(_primaryCamera))
        {
            _primaryCamera = opened.MaxBy(mediaSource.DurationOf);
            _primaryPlayer = _players[_primaryCamera];
            Duration = mediaSource.DurationOf(_primaryCamera);
        }

        session.OpenCameras = opened;
        ApplyPlaybackSpeed();

        var start = Clamp(startPosition, TimeSpan.Zero, SeekableEnd);
        if (start > TimeSpan.Zero)
        {
            await ForEachOpenPlayerAsync(player => player.SeekOnOpenAsync(SeekTargetFor(player, start)));
            token.ThrowIfCancellationRequested();
        }

        session.Source = mediaSource;
        session.IsOpen = true;
        OnPropertyChanged(nameof(OpenedMediaSource));
        Position = start;
        IsMediaOpen = true;

        if (play)
        {
            await PlayAllAsync();
        }

        Log.Information(
            "Opened clip playback. ClipName={ClipName}; Duration={Duration}; Start={Start}; IsPlaying={IsPlaying}; Cameras={Cameras}",
            clip.Name,
            mediaSource.Duration,
            start,
            IsPlaying,
            results.Where(result => result.Opened).Select(result => result.Key).Order().ToArray());
    }

    /// <summary>
    /// Says why a clip has no primary-camera footage to play.
    /// The builder drops a missing, locked, or damaged file alike, but each needs something different from the user: a locked file plays as soon as the other program lets go of it, and a moved clip needs a rescan.
    /// </summary>
    private string DescribeUnplayablePrimary(CamClip clip)
    {
        var camera = CameraNames.DisplayName(_primaryCamera);
        var paths = clip.Chunks
            .Select(chunk => chunk.Files.GetValueOrDefault(_primaryCamera)?.FullPath)
            .OfType<string>()
            .ToList();

        if (paths.Count == 0)
        {
            return $"No {camera} camera footage found.";
        }

        if (paths.Any(IsInUseByAnotherProgram))
        {
            return $"The {camera} camera video can't be read because another program is using it. Close that program, then press Play to try again.";
        }

        if (paths.Any(File.Exists))
        {
            return $"The {camera} camera video can't be read. The file may be damaged or incomplete.";
        }

        return $"The {camera} camera video can't be found. The clip may have been moved or deleted; rescan the folder to update the list.";
    }

    /// <summary>
    /// True when another program holds <paramref name="path"/> open without sharing it.
    /// Opens it the way the duration probe does, so a file this reports as free is one the probe could open too.
    /// </summary>
    private static bool IsInUseByAnotherProgram(string path)
    {
        const int ErrorSharingViolation = 32;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorSharingViolation)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> OpenCameraAsync(string camera, ICameraPlayer player, ClipMediaSource mediaSource)
    {
        if (!mediaSource.CameraPlaylistPaths.TryGetValue(camera, out var playlistPath) || !File.Exists(playlistPath))
        {
            return false;
        }

        try
        {
            if (await player.OpenAsync(playlistPath))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            Log.Warning(ex, "Camera player threw while opening. Camera={Camera}; File={File}", camera, playlistPath);
        }

        Log.Warning("Failed to open camera video. Camera={Camera}; File={File}", camera, playlistPath);
        return false;
    }

    /// <summary>
    /// The media-time position a freshly opened clip should start at: <see cref="EventLeadIn"/> before its event moment when one is locatable within the built media, or zero otherwise.
    /// Uses the same wall-clock-to-media-time mapping as the seek-bar event marker, so the auto-jump lands consistently with the marker the user sees.
    /// </summary>
    private static TimeSpan ResolveEventStartPosition(CamClip clip, ClipMediaSource mediaSource)
    {
        if (clip.Event is not { } camEvent || camEvent.Timestamp == default)
        {
            return TimeSpan.Zero;
        }

        if (mediaSource.ToMediaTime(camEvent.Timestamp) is not { } eventMediaTime)
        {
            return TimeSpan.Zero;
        }

        var start = eventMediaTime - EventLeadIn;
        return start < TimeSpan.Zero ? TimeSpan.Zero : start;
    }

    private async Task ResumeCoreAsync(CancellationToken token)
    {
        if (!IsSessionOpen)
            return;

        _resumeAfterScrub = false;

        if (_primaryPlayer.IsEnded || (Duration > TimeSpan.Zero && Position >= Duration - ReplayFromEndWindow))
        {
            // An ended player ignores Play until it is moved off the end, and a finished clip should replay from the top.
            await ForEachOpenPlayerAsync(player => player.SeekAsync(TimeSpan.Zero));
            Position = TimeSpan.Zero;
        }
        else
        {
            await AlignSecondaryCamerasAsync();
        }

        token.ThrowIfCancellationRequested();
        await PlayAllAsync();
    }

    /// <summary>
    /// Queues a reposition, or retargets one that is already queued and hasn't started.
    /// Each reposition pauses, seeks, and resumes every camera, so a burst of requests (a held arrow key) would otherwise replay one by one for seconds after the keys stop.
    /// </summary>
    private Task QueueSeek(TimeSpan target, bool accurate)
    {
        if (_queuedSeek is { } queued && ReferenceEquals(queued.Session, _session))
        {
            queued.Target = target;
            queued.Accurate |= accurate;
            return queued.Completion;
        }

        var seek = new QueuedSeek(_session, target, accurate);
        _queuedSeek = seek;
        seek.Completion = RunOperationAsync(_session, "Seek error", async _ =>
        {
            // From here on a new request queues a fresh seek instead of retargeting this one.
            if (ReferenceEquals(_queuedSeek, seek))
            {
                _queuedSeek = null;
            }

            // Relative seeks start from this target until it lands, because Position only moves once every camera has landed and a held key repeats sooner than that.
            _runningSeek = seek;
            try
            {
                await RepositionAsync(seek.Target, seek.Accurate);
            }
            finally
            {
                _runningSeek = null;
            }
        });

        if (ReferenceEquals(_queuedSeek, seek) && seek.Completion.IsCompleted)
        {
            // The operation was skipped outright (no session, or it was replaced), so nothing will clear the slot.
            _queuedSeek = null;
        }

        return seek.Completion;
    }

    /// <summary>
    /// Moves every camera to <paramref name="position"/>.
    /// Running players are paused first and resumed after: seeking a playing Flyleaf player hands the seek to its play thread, which lets cameras land at different times and drift apart.
    /// </summary>
    private async Task RepositionAsync(TimeSpan position, bool accurate)
    {
        if (!IsSessionOpen || Duration <= TimeSpan.Zero)
            return;

        _session.CheckAlignmentAt = null;
        var target = Clamp(position, TimeSpan.Zero, SeekableEnd);
        var playersRunning = IsPlaying && !_isScrubbing;

        if (playersRunning)
        {
            await ForEachOpenPlayerAsync(player => player.PauseAsync());
        }

        await ForEachOpenPlayerAsync(player => player.SeekAsync(SeekTargetFor(player, target), accurate));
        Position = target;

        if (playersRunning)
        {
            await PlayAllAsync();
        }
    }

    /// <summary>
    /// Seeks any paused side camera that has fallen out of step with the front back onto the front's frame.
    /// </summary>
    private Task AlignSecondaryCamerasAsync()
    {
        var anchor = _primaryPlayer.Position;
        var drifted = SecondaryPlayers()
            .Where(player => player.IsEnded || !IsAlignedWith(player, anchor, PausedAlignmentTolerance))
            .ToList();

        if (drifted.Count == 0)
        {
            return Task.CompletedTask;
        }

        Log.Debug("Realigning side cameras before resuming. Count={Count}; Anchor={Anchor}", drifted.Count, anchor);
        return Task.WhenAll(drifted.Select(player => player.SeekAsync(SeekTargetFor(player, anchor))));
    }

    /// <summary>
    /// Lines the just-paused cameras up on the front's moment, and moves the readout onto the frame the front then shows.
    /// </summary>
    private async Task LineUpPausedCamerasAsync()
    {
        // An ended front is parked by the end handler queued behind this.
        if (!IsSessionOpen || !_primaryPlayer.IsOpen || _primaryPlayer.IsEnded)
            return;

        var anchor = Clamp(_primaryPlayer.Position, TimeSpan.Zero, SeekableEnd);
        if (await LineUpCamerasAsync(anchor, _players.Values))
        {
            Position = anchor;
        }
    }

    /// <summary>
    /// Once playback has stopped, seeks each of <paramref name="players"/> that isn't showing the moment at <paramref name="anchor"/> onto it (or onto its own last frame when its footage ends sooner), so the still frame the user studies shows every camera at the same moment as the time readout.
    /// </summary>
    /// <remarks>
    /// Every camera runs its own clock.
    /// Faster than real time, a camera that can't decode every frame drops the late ones and restarts its clock wherever its decoder caught up, so at 16x the cameras drift up to a second and a half apart while playing.
    /// A camera's reported time also trails the frame it shows by up to a third of a second then, because the next frame is drawn before its time is published.
    /// So after fast playback no camera's position can be trusted, and every camera, the front included, is reseeked.
    /// At real time the positions are accurate, and only a camera that is actually out of step moves.
    /// </remarks>
    /// <returns>Whether the front was reseeked, in which case the readout has to follow it.</returns>
    private async Task<bool> LineUpCamerasAsync(TimeSpan anchor, IEnumerable<ICameraPlayer> players)
    {
        var positionsAreTrustworthy = PlaybackSpeed <= 1.0;
        var outOfStep = players
            .Where(player => player.IsOpen && !(positionsAreTrustworthy && IsAlignedWith(player, anchor, PausedAlignmentTolerance)))
            .ToList();

        if (outOfStep.Count == 0)
        {
            return false;
        }

        Log.Debug("Lining the cameras up after playback stopped. Count={Count}; Anchor={Anchor}; PlaybackSpeed={PlaybackSpeed}", outOfStep.Count, anchor, PlaybackSpeed);
        await Task.WhenAll(outOfStep.Select(player => player.SeekAsync(SeekTargetFor(player, anchor))));
        return outOfStep.Contains(_primaryPlayer);
    }

    /// <summary>
    /// The furthest the shared timeline can be seeked: the front's last frame, since the front drives the clock.
    /// </summary>
    private TimeSpan SeekableEnd => SeekTargetFor(_primaryPlayer, Duration);

    /// <summary>
    /// Where <paramref name="player"/> goes for a seek to <paramref name="position"/>: there, or its own last frame when its footage runs out sooner.
    /// </summary>
    private TimeSpan SeekTargetFor(ICameraPlayer player, TimeSpan position) =>
        _session?.SeekLimits.TryGetValue(player, out var limit) == true && position > limit ? limit : position;

    /// <summary>
    /// Whether <paramref name="player"/> already shows what a seek to <paramref name="anchor"/> would show it.
    /// </summary>
    private bool IsAlignedWith(ICameraPlayer player, TimeSpan anchor, TimeSpan tolerance)
    {
        var target = SeekTargetFor(player, anchor);

        // Past the end of its own footage a camera only has its last frame to show, and anywhere from its seek limit on already shows it.
        // Reseeking it there on every frame step would only make it jump back and forth.
        return target < anchor
            ? player.Position >= target
            : (player.Position - target).Duration() <= tolerance;
    }

    private async Task PlayAllAsync()
    {
        ApplyPlaybackSpeed();
        await ForEachOpenPlayerAsync(player => player.PlayAsync());

        // Play can land exactly as the front reaches its end, in which case the player is parked and the transport must not claim playback.
        IsPlaying = !_primaryPlayer.IsEnded;
    }

    private Task ForEachOpenPlayerAsync(Func<ICameraPlayer, Task> action) =>
        Task.WhenAll(_players.Values.Where(player => player.IsOpen).Select(action));

    private Task ClosePlayersAsync(bool onlyUnused = false, bool replacing = false) =>
        Task.WhenAll(_players.Where(pair => !onlyUnused || !pair.Value.IsOpen).Select(async pair =>
        {
            try
            {
                if (replacing)
                    await pair.Value.PrepareForReplacementAsync();
                else
                    await pair.Value.CloseAsync();
            }
            catch (Exception ex) when (ex is not ObjectDisposedException || !_isDisposed)
            {
                Log.Debug(ex, "Failed to close camera player. Camera={Camera}", pair.Key);
            }
        }));

    private void ResetPlaybackState()
    {
        IsMediaOpen = false;
        OnPropertyChanged(nameof(OpenedMediaSource));
        IsPlaying = false;
        Position = TimeSpan.Zero;
        Duration = TimeSpan.Zero;
    }

    /// <summary>
    /// Runs <paramref name="operation"/> once every earlier operation has finished, unless <paramref name="session"/> has been replaced in the meantime.
    /// Pass a null session for work that applies regardless of which clip is open (stop).
    /// </summary>
    private async Task RunOperationAsync(Session session, string errorPrefix, Func<CancellationToken, Task> operation)
    {
        if (_isDisposed)
            return;

        await _operationLock.WaitAsync();

        try
        {
            if (_isDisposed || (session is not null && (!ReferenceEquals(session, _session) || session.Token.IsCancellationRequested)))
            {
                return;
            }

            await operation(session?.Token ?? CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException) when (_isDisposed)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{ErrorPrefix}. ClipName={ClipName}; ClipPath={ClipPath}", errorPrefix, CurrentClip?.Name, CurrentClip?.FullPath);

            if (session is null || ReferenceEquals(session, _session))
            {
                ErrorMessage = $"{errorPrefix}: {ex.Message}";
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private void ApplyPlaybackSpeed()
    {
        foreach (var (camera, player) in _players)
        {
            try
            {
                player.Speed = PlaybackSpeed;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to apply playback speed. Camera={Camera}; PlaybackSpeed={PlaybackSpeed}", camera, PlaybackSpeed);
            }
        }
    }

    partial void OnPlaybackSpeedChanged(double oldValue, double newValue)
    {
        if (newValue <= 0)
        {
            Log.Warning("Ignoring invalid playback speed. PlaybackSpeed={PlaybackSpeed}", newValue);
            PlaybackSpeed = 1.0;
            return;
        }

        ApplyPlaybackSpeed();

        // Let the fast frames drain before comparing the players' clocks at normal speed.
        if (_session is { IsOpen: true } session)
            session.CheckAlignmentAt = oldValue > 1 && newValue == 1 && IsPlaying && !_isScrubbing
                ? _primaryPlayer.Position + TimeSpan.FromMilliseconds(350)
                : null;
    }

    private void OnCurrentClipChanged(object sender, CamClip clip)
    {
        OnPropertyChanged(nameof(CurrentClip));
        OnPropertyChanged(nameof(CanPlayPause));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoPrevious));

        if (clip is null || _isDisposed)
            return;

        Log.Debug(
            "Current clip changed. ClipName={ClipName}; ClipPath={ClipPath}; ClipIndex={ClipIndex}; ClipCount={ClipCount}",
            clip.Name,
            clip.FullPath,
            Playlist.CurrentIndex,
            Playlist.Clips.Count);

        // A clip reached through GoToClipAsync with a start position opens there instead of just before its event.
        _ = _requestedStart is { } start && start.Clip == clip
            ? OpenClipAsync(clip, start.Position, start.Play)
            : OpenClipAsync(clip);
    }

    private void OnPlaylistChanged(object sender, EventArgs e)
    {
        OnPropertyChanged(nameof(CurrentClip));
        OnPropertyChanged(nameof(CanPlayPause));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoPrevious));
    }

    private void OnPlayerEnded(object sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _primaryPlayer) || _session is not { IsOpen: true } session)
            return;

        _ = RunOperationAsync(session, "Playback error", async token =>
        {
            // Queued behind whatever was running when the end arrived; if that moved the front off its end (a replay, a seek back), this end no longer applies.
            if (!session.IsOpen || !_primaryPlayer.IsEnded)
                return;

            var wasPlaying = IsPlaying;
            var endPosition = _primaryPlayer.Position;
            IsPlaying = false;

            // Side cameras can run a few frames longer than the front; park them with it.
            await ForEachOpenPlayerAsync(player => player.PauseAsync());

            if (Duration - endPosition > PrematureEndTolerance)
            {
                await RecoverAsync(session, endPosition, wasPlaying, token);
                return;
            }

            // Deliberately no auto-advance to the next clip: each clip is its own incident, and the most likely follow-up is replaying it.
            // The media stays open so the scrubber and frame-step remain usable to review the final moments, and play replays from the start.
            // Past real time the front can reach its end on a frame most of a second early: it drops the frames it can't decode in time, then jumps its clock to the end without drawing the rest.
            // A side camera that lagged behind can still be mid-stream, half a second or more short of its own end.
            // So every camera is moved onto its last frame, and the readout follows a front that had to move.
            // These are paused seeks, which the Flyleaf player decodes at real time, so even a camera stopped mid-stream lands on a frame instead of parking its decoder.
            Position = await LineUpCamerasAsync(Duration, _players.Values) ? SeekableEnd : Duration;
        });
    }

    private void OnPlayerFailed(object sender, CameraPlaybackFailedEventArgs e)
    {
        if (!ReferenceEquals(sender, _primaryPlayer))
        {
            if (_session is { IsOpen: true } playing && playing.OpenCameras.Remove(CameraNameOf(sender)))
                OnPropertyChanged(nameof(OpenedMediaSource));

            Log.Warning(e.ErrorException, "Side camera playback failed. Camera={Camera}; ClipName={ClipName}", CameraNameOf(sender), CurrentClip?.Name);
            return;
        }

        if (_session is not { IsOpen: true } session)
            return;

        var failurePosition = Position;

        _ = RunOperationAsync(session, "Playback error", async token =>
        {
            if (!session.IsOpen)
                return;

            var wasPlaying = IsPlaying;
            IsPlaying = false;

            // A chunk whose moov is intact but whose media data is truncated makes Flyleaf fail rather than end when the concat demuxer dies mid-clip.
            // That gets the same recovery as a premature end; only a failure at the very end is reported as-is.
            if (Duration - failurePosition > PrematureEndTolerance)
            {
                Log.Warning(e.ErrorException, "Primary camera playback failed mid-clip; attempting recovery. ClipName={ClipName}; Position={Position}", session.Clip.Name, failurePosition);
                await RecoverAsync(session, failurePosition, wasPlaying, token);
                return;
            }

            Log.Error(e.ErrorException, "Media playback failed. ClipName={ClipName}; ClipPath={ClipPath}", session.Clip.Name, session.Clip.FullPath);
            ErrorMessage = $"Playback failed: {e.ErrorException?.Message}";
            session.IsOpen = false;
            IsMediaOpen = false;
        });
    }

    /// <summary>
    /// Handles the front camera stopping well short of <see cref="Duration"/>, which means the concat demuxer hit a corrupt or truncated chunk.
    /// Recovery is probe-first: rebuild with the current exclusions and let the builder's per-file probe find the culprit (the demuxer reads ahead of the presentation position, so the failure position can sit inside a healthy chunk).
    /// Only when the probe finds nothing new is the chunk containing the failure position excluded.
    /// Playback resumes on the footage where it failed, or where the following footage now begins when the chunk under the failure was excluded, and gives up after <see cref="MaxRecoveryAttemptsPerClip"/> attempts on one clip.
    /// </summary>
    private async Task RecoverAsync(Session session, TimeSpan failurePosition, bool wasPlaying, CancellationToken token)
    {
        var clip = session.Clip;
        var mediaSource = session.Source;
        failurePosition = Clamp(failurePosition, TimeSpan.Zero, Duration);

        var badChunkTimelineIndex = 0;
        for (var i = 0; i < mediaSource.ChunkStarts.Count && mediaSource.ChunkStarts[i] <= failurePosition; i++)
        {
            badChunkTimelineIndex = i;
        }

        var offsetInBadChunk = mediaSource.ChunkStarts.Count > 0 ? failurePosition - mediaSource.ChunkStarts[badChunkTimelineIndex] : TimeSpan.Zero;
        var positionDerivedIndex = MapTimelineIndexToOriginalChunkIndex(clip, session.ExcludedChunks, badChunkTimelineIndex);

        if (session.RecoveryAttempts >= MaxRecoveryAttemptsPerClip)
        {
            GiveUpOnClip(session, positionDerivedIndex);
            return;
        }

        session.RecoveryAttempts++;

        Log.Warning(
            "Premature end of playback detected; attempting corrupt-chunk recovery. ClipName={ClipName}; FailurePosition={FailurePosition}; Duration={Duration}; Attempt={Attempt}",
            clip.Name,
            failurePosition,
            Duration,
            session.RecoveryAttempts);

        var excludedBefore = session.ExcludedChunks.ToHashSet();
        var rebuilt = await Task.Run(() => _mediaSourceBuilder.Build(clip, excludedBefore, token), token);

        if (rebuilt.AutoExcludedChunkIndices.Any(index => !excludedBefore.Contains(index)))
        {
            Log.Warning("Probe found unreadable chunk(s); excluding them. ClipName={ClipName}; AutoExcludedChunkIndices={AutoExcludedChunkIndices}", clip.Name, rebuilt.AutoExcludedChunkIndices);
        }
        else
        {
            // Probe-clean corruption (moov intact, media data bad): exclude the chunk containing the failure position and rebuild.
            if (positionDerivedIndex < 0 || !session.ExcludedChunks.Add(positionDerivedIndex) || session.ExcludedChunks.Count >= clip.Chunks.Count)
            {
                GiveUpOnClip(session, positionDerivedIndex);
                return;
            }

            Log.Warning("Excluding the chunk containing the failure position. ClipName={ClipName}; BadChunkIndex={BadChunkIndex}", clip.Name, positionDerivedIndex);
            var exclusions = session.ExcludedChunks.ToHashSet();
            rebuilt = await Task.Run(() => _mediaSourceBuilder.Build(clip, exclusions, token), token);
        }

        if (rebuilt.ChunkStarts.Count == 0)
        {
            GiveUpOnClip(session, positionDerivedIndex);
            return;
        }

        token.ThrowIfCancellationRequested();

        // A file that turns unreadable mid-playback fails as the demuxer reaches it, at the end of the healthy chunk before it.
        // Resuming at that chunk's start would replay up to a minute the user just watched, so playback picks up on the same footage instead.
        var excludedAfter = session.ExcludedChunks.Union(rebuilt.AutoExcludedChunkIndices).ToHashSet();
        var resumePosition = MapChunkOffsetToTimeline(rebuilt, excludedAfter, positionDerivedIndex, offsetInBadChunk);
        await OpenSourceAsync(session, rebuilt, resumePosition, wasPlaying, token);
    }

    private void GiveUpOnClip(Session session, int badChunkIndex)
    {
        Log.Error(
            "Giving up on clip playback after repeated unreadable chunks. ClipName={ClipName}; ClipPath={ClipPath}; BadChunkIndex={BadChunkIndex}; Attempts={Attempts}",
            session.Clip.Name,
            session.Clip.FullPath,
            badChunkIndex,
            session.RecoveryAttempts);

        ErrorMessage = EncryptedClipDetector.LooksEncrypted(session.Clip)
            ? EncryptedClipMessage
            : "Playback stopped: too many unreadable video files.";
        session.IsOpen = false;
        IsPlaying = false;
        IsMediaOpen = false;
    }

    /// <summary>
    /// Maps an index into the currently opened (possibly already-shrunk) timeline back to the corresponding index in the original clip's chunks, accounting for chunks already excluded.
    /// </summary>
    private static int MapTimelineIndexToOriginalChunkIndex(CamClip clip, IReadOnlySet<int> excluded, int timelineIndex)
    {
        var remaining = timelineIndex;

        for (var originalIndex = 0; originalIndex < clip.Chunks.Count; originalIndex++)
        {
            if (excluded.Contains(originalIndex))
            {
                continue;
            }

            if (remaining == 0)
            {
                return originalIndex;
            }

            remaining--;
        }

        return -1;
    }

    /// <summary>
    /// Finds where the footage <paramref name="offsetInChunk"/> into the clip's chunk <paramref name="chunkIndex"/> sits on <paramref name="source"/>, a timeline built without the chunks in <paramref name="excluded"/>.
    /// An excluded chunk has no footage left to show, so a moment inside one lands where the next surviving chunk begins, or at the end when none follows.
    /// </summary>
    private static TimeSpan MapChunkOffsetToTimeline(ClipMediaSource source, IReadOnlySet<int> excluded, int chunkIndex, TimeSpan offsetInChunk)
    {
        var timelineIndex = 0;
        for (var index = 0; index < chunkIndex; index++)
        {
            if (!excluded.Contains(index))
            {
                timelineIndex++;
            }
        }

        if (timelineIndex >= source.ChunkStarts.Count)
        {
            return source.Duration;
        }

        var chunkStart = source.ChunkStarts[timelineIndex];
        if (excluded.Contains(chunkIndex))
        {
            return chunkStart;
        }

        var chunkEnd = timelineIndex + 1 < source.ChunkStarts.Count ? source.ChunkStarts[timelineIndex + 1] : source.Duration;
        return Clamp(chunkStart + offsetInChunk, chunkStart, chunkEnd);
    }

    private void OnPositionChanged(object sender, CameraPositionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _primaryPlayer) || !IsSessionOpen)
            return;

        Position = Clamp(e.Position, TimeSpan.Zero, Duration);
        if (_session.CheckAlignmentAt is not { } checkAt || Position < checkAt)
            return;

        _session.CheckAlignmentAt = null;
        _ = RunOperationAsync(_session, "Playback error", async _ =>
        {
            if (!IsSessionOpen || !IsPlaying || _isScrubbing || PlaybackSpeed != 1 || _primaryPlayer.IsEnded)
                return;

            // A full seek costs several hundred milliseconds, so ignore ordinary clock jitter.
            var anchor = _primaryPlayer.Position;
            if (SecondaryPlayers().Any(player => !IsAlignedWith(player, anchor, TimeSpan.FromMilliseconds(200))))
                await RepositionAsync(anchor, accurate: true);
        });
    }

    private string CameraNameOf(object sender) =>
        _players.FirstOrDefault(pair => ReferenceEquals(pair.Value, sender)).Key ?? "unknown";

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min)
            return min;

        if (value > max)
            return max;

        return value;
    }

    private sealed class QueuedSeek(Session session, TimeSpan target, bool accurate)
    {
        public Session Session { get; } = session;

        public TimeSpan Target { get; set; } = target;

        public bool Accurate { get; set; } = accurate;

        public Task Completion { get; set; }
    }

    /// <summary>
    /// One opened (or opening) clip.
    /// Replacing or stopping the session cancels its token, which is how in-flight and queued work learns it no longer applies.
    /// </summary>
    private sealed class Session(CamClip clip)
    {
        private readonly CancellationTokenSource _cts = new();

        public CamClip Clip { get; } = clip;

        public ClipMediaSource Source { get; set; }

        /// <summary>
        /// The furthest each player can be seeked and still land on one of its own frames (see <see cref="EndSeekMargin"/>).
        /// </summary>
        public IReadOnlyDictionary<ICameraPlayer, TimeSpan> SeekLimits { get; set; } = new Dictionary<ICameraPlayer, TimeSpan>();

        public HashSet<string> OpenCameras { get; set; } = [];

        /// <summary>True once the available cameras are open and positioned.</summary>
        public bool IsOpen { get; set; }

        public HashSet<int> ExcludedChunks { get; } = [];

        public TimeSpan? CheckAlignmentAt { get; set; }

        public int RecoveryAttempts { get; set; }

        public CancellationToken Token => _cts.Token;

        public void Cancel()
        {
            IsOpen = false;
            _cts.Cancel();
        }
    }
}
