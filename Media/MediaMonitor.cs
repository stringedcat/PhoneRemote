using System.Runtime.Versioning;
using Windows.Media.Control;

namespace PhoneRemote.Media;

/// <summary>
/// What the phone needs to render a now-playing panel. Position is a point-in-time
/// reading: the client extrapolates forward from it while <see cref="IsPlaying"/>
/// is true, rather than us pushing a frame every second.
/// </summary>
internal sealed record MediaSnapshot
{
    public bool HasSession { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Source { get; init; } = "";
    public bool IsPlaying { get; init; }
    public bool CanSeek { get; init; }
    public double Position { get; init; }
    public double Duration { get; init; }

    public static readonly MediaSnapshot Empty = new();
}

/// <summary>
/// Watches the Windows System Media Transport Controls sessions -- the same
/// source the volume-key overlay reads -- and raises an event whenever the
/// active player changes track, pauses, or seeks.
///
/// Reading SMTC rather than a specific player means this works for Spotify,
/// VLC, a browser tab, or anything else that registers a session, with no
/// per-application code. The tradeoff is that it reports only what SMTC
/// models: no queue, no library, no shuffle state.
/// </summary>
[SupportedOSPlatform("windows10.0.17763.0")]
internal sealed class MediaMonitor : IDisposable
{
    private readonly ILogger<MediaMonitor> _logger;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private CancellationTokenSource? _resyncLoop;

    public MediaMonitor(ILogger<MediaMonitor> logger) => _logger = logger;

    /// <summary>Raised whenever the snapshot may have changed.</summary>
    public event Func<MediaSnapshot, Task>? Changed;

    public async Task StartAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.CurrentSessionChanged += OnSessionListChanged;
        _manager.SessionsChanged += OnSessionListChanged;
        BindSession();

        // SMTC only raises timeline events when a player bothers to report one,
        // and some report rarely or never. A slow resync keeps the progress bar
        // honest without pushing a frame every second.
        _resyncLoop = new CancellationTokenSource();
        _ = ResyncLoopAsync(_resyncLoop.Token);

        await PublishAsync();
    }

    private async Task ResyncLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                // Re-pick each tick: the user can start playing in another app
                // without either manager-level event firing.
                BindSession();
                await PublishAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private void OnSessionListChanged(
        GlobalSystemMediaTransportControlsSessionManager sender, object args)
    {
        BindSession();
        _ = PublishAsync();
    }

    /// <summary>
    /// Chooses which player the phone should show.
    ///
    /// GetCurrentSession returns exactly one session -- whichever Windows last
    /// considered current -- which is routinely the wrong one when several
    /// apps have registered. A paused browser tab outranking actively playing
    /// music is the common case. Preferring a session that is actually playing
    /// matches what the user means by "what is playing".
    /// </summary>
    private GlobalSystemMediaTransportControlsSession? PickSession()
    {
        if (_manager is null) return null;

        try
        {
            foreach (var candidate in _manager.GetSessions())
            {
                if (candidate.GetPlaybackInfo().PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate media sessions");
        }

        // Nothing playing: fall back to whatever Windows calls current, so a
        // paused track still shows rather than the panel vanishing.
        return _manager.GetCurrentSession();
    }

    private void BindSession()
    {
        var next = PickSession();

        // Rebinding to the same session every resync tick would churn event
        // subscriptions for nothing.
        if (ReferenceEquals(next, _session)) return;

        Unsubscribe(_session);
        _session = next;
        Subscribe(_session);
    }

    private void Subscribe(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return;
        session.MediaPropertiesChanged += OnSessionChanged;
        session.PlaybackInfoChanged += OnSessionChanged;
        session.TimelinePropertiesChanged += OnSessionChanged;
    }

    private void Unsubscribe(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return;
        session.MediaPropertiesChanged -= OnSessionChanged;
        session.PlaybackInfoChanged -= OnSessionChanged;
        session.TimelinePropertiesChanged -= OnSessionChanged;
    }

    // All three session events carry different arg types but need identical
    // handling, so they funnel through one object-typed handler.
    private void OnSessionChanged(object? sender, object args) => _ = PublishAsync();

    /// <summary>Every registered session, for diagnosing which players SMTC can see.</summary>
    public IReadOnlyList<string> DescribeSessions()
    {
        if (_manager is null) return [];

        try
        {
            return _manager.GetSessions()
                .Select(session =>
                {
                    var status = session.GetPlaybackInfo().PlaybackStatus;
                    return $"{session.SourceAppUserModelId} [{status}]";
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to describe media sessions");
            return [];
        }
    }

    public async Task PublishAsync()
    {
        if (Changed is null) return;

        try
        {
            await Changed(await ReadAsync());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to publish media snapshot");
        }
    }

    private async Task<MediaSnapshot> ReadAsync()
    {
        var session = _session;
        if (session is null) return MediaSnapshot.Empty;

        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            var duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
            var position = (timeline.Position - timeline.StartTime).TotalSeconds;

            return new MediaSnapshot
            {
                HasSession = true,
                Title = properties?.Title ?? "",
                Artist = properties?.Artist ?? "",
                Source = FriendlySource(session.SourceAppUserModelId),
                IsPlaying = playback.PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                CanSeek = playback.Controls.IsPlaybackPositionEnabled,
                Position = Math.Max(position, 0),
                Duration = Math.Max(duration, 0)
            };
        }
        catch (Exception ex)
        {
            // A session can disappear between the null check and the read.
            _logger.LogDebug(ex, "Failed to read media session");
            return MediaSnapshot.Empty;
        }
    }

    /// <summary>
    /// Turns an app user model id into something worth showing. These arrive as
    /// anything from "Spotify.exe" to a long Store package id.
    /// </summary>
    private static string FriendlySource(string? appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId)) return "";

        var name = appUserModelId;

        // Store ids look like "Publisher.App_hash!App" -- the leaf is the useful part.
        var bang = name.LastIndexOf('!');
        if (bang >= 0 && bang < name.Length - 1) name = name[(bang + 1)..];

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        var dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1) name = name[(dot + 1)..];

        return name;
    }

    /// <summary>Seeks the active session. Returns false if it refuses or there is none.</summary>
    public async Task<bool> SeekAsync(double seconds)
    {
        var session = _session;
        if (session is null) return false;

        try
        {
            var timeline = session.GetTimelineProperties();
            var target = timeline.StartTime + TimeSpan.FromSeconds(Math.Max(seconds, 0));
            // TryChangePlaybackPositionAsync takes 100ns ticks, not milliseconds.
            var accepted = await session.TryChangePlaybackPositionAsync(target.Ticks);
            await PublishAsync();
            return accepted;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Seek failed");
            return false;
        }
    }

    public void Dispose()
    {
        _resyncLoop?.Cancel();
        _resyncLoop?.Dispose();

        if (_manager is not null)
        {
            _manager.CurrentSessionChanged -= OnSessionListChanged;
            _manager.SessionsChanged -= OnSessionListChanged;
        }

        Unsubscribe(_session);
    }
}
