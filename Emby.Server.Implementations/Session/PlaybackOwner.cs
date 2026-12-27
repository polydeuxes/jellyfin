using System;
using System.Collections.Generic;
using MediaBrowser.Model.Session;

namespace Emby.Server.Implementations.Session;

/// <summary>
/// Orders reports for one session. The caller holds the owner lock while making
/// a decision and applying it to the session, never while loading media information.
/// </summary>
internal sealed class PlaybackOwner
{
    // Bound the history for clients that switch streams repeatedly without stopping.
    private const int MaxRetiredDeliveries = 8;
    private readonly List<string> _retired = [];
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

            Accept(report.Info);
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
        _retired.Clear();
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
            Accept(start);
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
    {
        if (_current is null || Matches(_current, info.PlaySessionId))
        {
            return false;
        }

        // A stream switch can introduce a new ID through progress alone.
        if (info.PlaybackStartTimeTicks > 0 && _current.PlaybackStartTimeTicks > 0
            && info.PlaybackStartTimeTicks != _current.PlaybackStartTimeTicks)
        {
            return info.PlaybackStartTimeTicks < _current.PlaybackStartTimeTicks;
        }

        return _retired.Contains(info.PlaySessionId);
    }

    private void Accept(PlaybackProgressInfo info)
    {
        if (_current?.PlaySessionId != info.PlaySessionId)
        {
            _retired.Remove(info.PlaySessionId);
        }

        if (_current is not null && !Matches(_current, info.PlaySessionId))
        {
            if (_retired.Count == MaxRetiredDeliveries)
            {
                _retired.RemoveAt(0);
            }

            _retired.Add(_current.PlaySessionId);
        }

        _current = info;
        _revision++;
    }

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
