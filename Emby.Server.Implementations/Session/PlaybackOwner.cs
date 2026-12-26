using System;
using MediaBrowser.Model.Session;

namespace Emby.Server.Implementations.Session;

/// <summary>
/// Orders reports for one session. The caller holds the owner lock while making
/// a decision and applying it to the session, never while loading media information.
/// </summary>
internal sealed class PlaybackOwner
{
    private PlaybackProgressInfo? _current;
    private PlaybackProgressInfo? _pendingStart;
    private Decision _startDecision;
    private long _revision;

    internal enum ReportKind
    {
        Start,
        Progress,
        Timer
    }

    internal enum Decision
    {
        Ignore,
        Apply,
        NotifyStartOnly
    }

    internal PendingReport? Begin(PlaybackProgressInfo info, ReportKind kind)
    {
        switch (kind)
        {
            case ReportKind.Start:
                _pendingStart = info;
                _startDecision = Decision.Apply;
                break;
            case ReportKind.Timer when !ReferenceEquals(info, _current):
            case ReportKind.Progress when IsOlderPlayback(info):
                return null;
        }

        return new PendingReport(info, kind, _revision, _pendingStart);
    }

    internal Decision Complete(PendingReport report)
    {
        if (report.Kind == ReportKind.Start)
        {
            return CompleteStart(report.Info);
        }

        // A stop can invalidate the first progress lookup even when there
        // was no current report before or after the stop.
        if (report.Revision != _revision)
        {
            return Decision.Ignore;
        }

        if (report.Kind == ReportKind.Progress)
        {
            if (_pendingStart is not null && ReferenceEquals(report.PendingStart, _pendingStart))
            {
                ObserveProgressDuringStart(_pendingStart, report.Info);
            }

            _current = report.Info;
            _revision++;
        }

        return Decision.Apply;
    }

    internal bool TryStop(string? playSessionId)
    {
        if (Matches(_pendingStart, playSessionId))
        {
            _pendingStart = null;
        }

        if (!Matches(_current, playSessionId))
        {
            return false;
        }

        _current = null;
        _revision++;
        return true;
    }

    private Decision CompleteStart(PlaybackProgressInfo start)
    {
        if (!ReferenceEquals(_pendingStart, start))
        {
            return Decision.Ignore;
        }

        _pendingStart = null;
        if (_startDecision == Decision.Apply)
        {
            _current = start;
            _revision++;
        }

        return _startDecision;
    }

    private void ObserveProgressDuringStart(PlaybackProgressInfo start, PlaybackProgressInfo progress)
    {
        if (progress.ItemId == start.ItemId && Matches(start, progress.PlaySessionId))
        {
            // Publish the start once without rewinding the position.
            _startDecision = Decision.NotifyStartOnly;
            return;
        }

        // Progress can switch streams without a start. When the clocks cannot
        // order them, a refresh of the previous playback leaves the start pending.
        var startTicks = start.PlaybackStartTimeTicks;
        var progressTicks = progress.PlaybackStartTimeTicks;
        var supersedesStart = startTicks > 0 && progressTicks > 0 && startTicks != progressTicks
            ? progressTicks > startTicks
            : _current is null || !Matches(_current, progress.PlaySessionId);
        if (supersedesStart)
        {
            _pendingStart = null;
        }
    }

    private bool IsOlderPlayback(PlaybackProgressInfo info)
        => info.PlaybackStartTimeTicks > 0
            && info.PlaybackStartTimeTicks < _current?.PlaybackStartTimeTicks
            && !Matches(_current, info.PlaySessionId);

    // Clients that omit a playback ID retain the existing session-wide behavior.
    private static bool Matches(PlaybackProgressInfo? report, string? playSessionId)
        => string.IsNullOrWhiteSpace(report?.PlaySessionId)
            || string.IsNullOrWhiteSpace(playSessionId)
            || string.Equals(report.PlaySessionId, playSessionId, StringComparison.Ordinal);

    internal readonly record struct PendingReport(
        PlaybackProgressInfo Info,
        ReportKind Kind,
        long Revision,
        PlaybackProgressInfo? PendingStart);
}
