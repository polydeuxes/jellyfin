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
    private const int MaxPreviousDeliveries = 8;
    private readonly List<PreviousDelivery> _previous = [];
    private bool _started;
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
        ReportOnly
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
                return null;
            case ReportKind.Progress:
                var previous = _previous.Find(p => p.Id == info.PlaySessionId);
                if (previous is not null)
                {
                    return previous.ItemId == info.ItemId
                        ? new PendingReport(info, kind, _revision, _pendingStart, previous)
                        : null;
                }

                if (IsOlderPlayback(info))
                {
                    return null;
                }

                break;
        }

        return new PendingReport(info, kind, _revision, _pendingStart);
    }

    internal Decision Complete(PendingReport report)
    {
        if (report.Kind == ReportKind.Start)
        {
            return CompleteStart(report.Info);
        }

        if (report.Previous is { } previous)
        {
            // Recheck this playback after lookup, independently of display updates.
            if (!_previous.Contains(previous))
            {
                return Decision.Ignore;
            }

            if (_current is not null)
            {
                Remember(previous.Id, previous.ItemId);
                return Decision.ReportOnly;
            }

            // The selected playback stopped. Promote a survivor on its next report.
            Accept(report.Info, true);
            return Decision.Apply;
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

            Accept(report.Info, false);
        }

        return Decision.Apply;
    }

    internal bool TryStop(string? playSessionId, bool invalidPosition)
    {
        if (Matches(_pendingStart, playSessionId))
        {
            _pendingStart = null;
        }

        if (!string.IsNullOrWhiteSpace(playSessionId))
        {
            if (!invalidPosition)
            {
                Remember(playSessionId, null);
            }

            if (!Matches(_current, playSessionId))
            {
                return false;
            }
        }
        else
        {
            _previous.Clear();
        }

        _current = null;
        _started = false;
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
            Accept(start, true);
        }

        return _startDecision;
    }

    private void ObserveProgressDuringStart(PlaybackProgressInfo start, PlaybackProgressInfo progress)
    {
        if (progress.ItemId == start.ItemId && Matches(start, progress.PlaySessionId))
        {
            // Publish the start once without rewinding the position.
            _startDecision = Decision.ReportOnly;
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
        return info.PlaybackStartTimeTicks > 0 && _current.PlaybackStartTimeTicks > 0
            && info.PlaybackStartTimeTicks < _current.PlaybackStartTimeTicks;
    }

    private void Accept(PlaybackProgressInfo info, bool start)
    {
        var changed = _current is null || !Matches(_current, info.PlaySessionId);
        if (changed && _current is not null)
        {
            // Separate starts can coexist. A new ID on progress alone is a
            // delivery replacement, so its predecessor cannot report again.
            Remember(_current.PlaySessionId, start && _started ? _current.ItemId : null);
        }

        if (start)
        {
            _previous.RemoveAll(p => p.Id == info.PlaySessionId);
        }

        _started = start || (!changed && _started);
        _current = info;
        _revision++;
    }

    private void Remember(string id, Guid? itemId)
    {
        _previous.RemoveAll(p => p.Id == id);
        if (_previous.Count == MaxPreviousDeliveries)
        {
            _previous.RemoveAt(0);
        }

        _previous.Add(new PreviousDelivery(id, itemId));
    }

    // A null item marks a stopped or superseded delivery. Object identity
    // distinguishes a new start that reuses an old ID during a media lookup.
    internal sealed class PreviousDelivery(string id, Guid? itemId)
    {
        internal string Id { get; } = id;

        internal Guid? ItemId { get; } = itemId;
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
        PlaybackProgressInfo? PendingStart,
        PreviousDelivery? Previous = null);
}
