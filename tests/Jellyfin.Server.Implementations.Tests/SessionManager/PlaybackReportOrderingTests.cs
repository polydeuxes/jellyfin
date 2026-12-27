using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.SessionManager;

public class PlaybackReportOrderingTests
{
    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("stop")]
    public async Task BackgroundLookupIsOrderedWithinItsOwnPlayback(string action)
    {
        var item = new Video { Id = Guid.NewGuid() };
        var library = new Mock<ILibraryManager>();
        library.Setup(x => x.GetItemById(item.Id)).Returns(item);
        var dto = new Mock<IDtoService>();
        dto.Setup(x => x.GetBaseItemDto(item, It.IsAny<DtoOptions>(), It.IsAny<User?>(), It.IsAny<BaseItem?>()))
            .Returns(new BaseItemDto { Id = item.Id });
        var pending = new TaskCompletionSource<MediaSourceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sources = new Mock<IMediaSourceManager>();
        sources.Setup(x => x.GetMediaSource(item, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        await using var manager = CreateSessionManager(library.Object, dto.Object, sources.Object);
        var session = await CreateSession(manager);
        var first = new BaseItemDto { Id = item.Id };
        var second = new BaseItemDto { Id = Guid.NewGuid() };
        await manager.OnPlaybackStart(new PlaybackStartInfo { SessionId = session.Id, PlaySessionId = "A", ItemId = first.Id, Item = first, IsPaused = true });
        await manager.OnPlaybackStart(new PlaybackStartInfo { SessionId = session.Id, PlaySessionId = "B", ItemId = second.Id, Item = second, IsPaused = true });
        long? position = null;
        manager.PlaybackProgress += (_, e) =>
        {
            if (e.PlaySessionId == "A" && !e.IsAutomated)
            {
                position = e.PlaybackPositionTicks;
            }
        };

        var lookup = manager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            ItemId = first.Id,
            PositionTicks = 10,
            IsPaused = true
        });
        Assert.False(lookup.IsCompleted);
        if (action == "stop")
        {
            await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = "A" });
        }
        else
        {
            var target = action == "A" ? first : second;
            await manager.OnPlaybackProgress(new PlaybackProgressInfo
            {
                SessionId = session.Id,
                PlaySessionId = action,
                ItemId = target.Id,
                Item = target,
                PositionTicks = 20,
                IsPaused = true
            });
        }

        pending.SetResult(new MediaSourceInfo { MediaStreams = [] });
        await lookup;
        Assert.Equal(action == "stop" ? (long?)null : action == "A" ? 20L : 10L, position);
        Assert.Same(second, session.NowPlayingItem);
    }

    [Theory]
    [InlineData(false, false, 0L)]
    [InlineData(false, true, 100L)]
    [InlineData(true, false, 100L)]
    [InlineData(true, true, 0L)]
    public async Task IndependentPlaybackReportsKeepTheirOwnProgress(bool sameRecording, bool stopSelected, long clock)
    {
        await using var manager = CreateSessionManager();
        var session = await CreateSession(manager);
        var first = Guid.NewGuid();
        var second = sameRecording ? first : Guid.NewGuid();

        Task Start(string id, Guid item, long ticks) => manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = id,
            PlaybackStartTimeTicks = ticks,
            ItemId = item,
            Item = new BaseItemDto { Id = item },
            IsPaused = true
        });

        Task Progress(string id, Guid item, long position) => manager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = id,
            PlaybackStartTimeTicks = id == "A" ? clock : clock * 2,
            ItemId = item,
            Item = new BaseItemDto { Id = item },
            MediaSourceId = "source-" + id,
            PositionTicks = position,
            IsPaused = true
        });

        await Start("A", first, clock);
        await Start("B", second, clock * 2);
        var firstCount = 0;
        var secondCount = 0;
        manager.PlaybackProgress += (_, e) =>
        {
            if (!e.IsAutomated)
            {
                Assert.Equal("source-" + e.PlaySessionId, e.MediaSourceId);
                Assert.Equal(e.PlaySessionId == "A" ? ++firstCount * 10L : ++secondCount * 100L, e.PlaybackPositionTicks);
            }
        };

        for (var i = 1; i <= 10; i++)
        {
            await Progress("B", second, i * 100L);
            await Progress("A", first, i * 10L);
            var display = manager.ToSessionInfoDto(session);
            Assert.Equal(second, display.NowPlayingItem?.Id);
            Assert.Equal(i * 100L, display.PlayState?.PositionTicks);
        }

        Assert.Equal((10, 10), (firstCount, secondCount));
        var stopped = stopSelected ? "B" : "A";
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = stopped });
        await Progress(stopped, stopSelected ? second : first, 9999);
        await Progress(stopSelected ? "A" : "B", stopSelected ? first : second, stopSelected ? 110 : 1100);
        Assert.Equal(stopSelected ? (11, 10) : (10, 11), (firstCount, secondCount));
        Assert.Equal(stopSelected ? 110L : 1100L, session.PlayState.PositionTicks);
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("other")]
    public async Task LateStopOnlyReleasesTheOriginalLiveStream(string replacementStream)
    {
        var sources = new Mock<IMediaSourceManager>();
        await using var manager = CreateSessionManager(mediaSourceManager: sources.Object);
        var session = await CreateSession(manager);
        await manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            LiveStreamId = "shared",
            IsPaused = true
        });
        await manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "B",
            LiveStreamId = replacementStream,
            IsPaused = true
        });

        await manager.OnPlaybackStopped(new PlaybackStopInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            LiveStreamId = "shared"
        });

        sources.Verify(x => x.CloseLiveStream(replacementStream), Times.Never);
        Assert.Equal(replacementStream, session.PlayState.LiveStreamId);
        await manager.OnPlaybackStopped(new PlaybackStopInfo
        {
            SessionId = session.Id,
            PlaySessionId = "B",
            LiveStreamId = replacementStream
        });
        sources.Verify(x => x.CloseLiveStream("shared"), Times.Once);
        sources.Verify(x => x.CloseLiveStream(replacementStream), Times.Once);
    }

    [Fact]
    public async Task InvalidStopRejectsTimerButAllowsFreshClientProgress()
    {
        await using var manager = CreateSessionManager();
        var session = await CreateSession(manager);
        var report = new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            Item = new BaseItemDto(),
            PositionTicks = 10,
            IsPaused = true
        };
        await manager.OnPlaybackProgress(report);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => manager.OnPlaybackStopped(new PlaybackStopInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            PositionTicks = -1
        }));
        Assert.Same(report.Item, session.NowPlayingItem);

        report.PositionTicks = 20;
        await manager.OnPlaybackProgress(report, true);
        Assert.Equal(10L, session.PlayState.PositionTicks);

        await manager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            PositionTicks = 30,
            IsPaused = true
        });
        Assert.Equal(30L, session.PlayState.PositionTicks);
    }

    [Theory]
    [InlineData("A", 100L, false, true)]
    [InlineData("B", 100L, false, true)]
    [InlineData("B", 200L, false, true)]
    [InlineData("B", 0L, false, true)]
    [InlineData("B", 50L, false, false)]
    [InlineData("B", 0L, true, false)]
    public async Task DelayedStartRespectsClientProgress(string progressId, long clock, bool progressFromPreviousPlayback, bool progressWins)
    {
        var item = new Video { Id = Guid.NewGuid() };
        var library = new Mock<ILibraryManager>();
        library.Setup(x => x.GetItemById(item.Id)).Returns(item);
        var dto = new Mock<IDtoService>();
        dto.Setup(x => x.GetBaseItemDto(item, It.IsAny<DtoOptions>(), It.IsAny<User?>(), It.IsAny<BaseItem?>()))
            .Returns(new BaseItemDto { Id = item.Id });
        var pending = new TaskCompletionSource<MediaSourceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sources = new Mock<IMediaSourceManager>();
        sources.Setup(x => x.GetMediaSource(item, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var events = new Mock<IEventManager>();
        await using var manager = CreateSessionManager(library.Object, dto.Object, sources.Object, events.Object);
        var session = await CreateSession(manager);
        if (progressFromPreviousPlayback)
        {
            await manager.OnPlaybackStart(new PlaybackStartInfo
            {
                SessionId = session.Id,
                PlaySessionId = progressId,
                IsPaused = true
            });
        }

        var start = manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            PlaybackStartTimeTicks = 100,
            ItemId = item.Id,
            PositionTicks = 0,
            IsPaused = true
        });
        Assert.False(start.IsCompleted);
        var progress = new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = progressId,
            PlaybackStartTimeTicks = clock,
            ItemId = item.Id,
            Item = new BaseItemDto { Id = item.Id },
            PositionTicks = TimeSpan.FromMinutes(2).Ticks,
            IsPaused = true
        };
        await manager.OnPlaybackProgress(progress);
        Assert.Equal(progress.PositionTicks, session.PlayState.PositionTicks);

        pending.SetResult(new MediaSourceInfo { MediaStreams = [] });
        await start;

        var expected = progressWins ? progress.PositionTicks : 0L;
        Assert.Equal(expected, session.PlayState.PositionTicks);
        Assert.Equal(expected, session.LastPlaybackCheckInPositionTicks);
        events.Verify(
            x => x.PublishAsync(It.Is<PlaybackStartEventArgs>(e => e.PlaySessionId == "A")),
            progressWins && progressId != "A" ? Times.Never() : Times.Once());

        var activeId = progressWins ? progressId : "A";
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = activeId == "A" ? "B" : "A" });
        Assert.Equal(expected, session.PlayState.PositionTicks);
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = activeId });
        Assert.Null(session.PlayState.PositionTicks);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DelayedLookupCannotUndoReplacementOrStop(bool isStart, bool replace)
    {
        var item = new Video { Id = Guid.NewGuid() };
        var library = new Mock<ILibraryManager>();
        library.Setup(x => x.GetItemById(item.Id)).Returns(item);
        var dto = new Mock<IDtoService>();
        dto.Setup(x => x.GetBaseItemDto(item, It.IsAny<DtoOptions>(), It.IsAny<User?>(), It.IsAny<BaseItem?>()))
            .Returns(new BaseItemDto { Id = item.Id });
        var pending = new TaskCompletionSource<MediaSourceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sources = new Mock<IMediaSourceManager>();
        sources.Setup(x => x.GetMediaSource(item, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        await using var manager = CreateSessionManager(library.Object, dto.Object, sources.Object);
        var session = await CreateSession(manager);
        PlaybackProgressInfo report = isStart ? new PlaybackStartInfo() : new PlaybackProgressInfo();
        report.SessionId = session.Id;
        report.PlaySessionId = "A";
        report.ItemId = item.Id;
        report.IsPaused = true;
        var lookup = report is PlaybackStartInfo start
            ? manager.OnPlaybackStart(start)
            : manager.OnPlaybackProgress(report);
        Assert.False(lookup.IsCompleted);
        var next = new BaseItemDto { Id = Guid.NewGuid() };
        if (replace)
        {
            await manager.OnPlaybackStart(new PlaybackStartInfo
            {
                SessionId = session.Id,
                PlaySessionId = "B",
                ItemId = next.Id,
                Item = next,
                IsPaused = true
            });
        }
        else
        {
            await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = "A" });
        }

        pending.SetResult(new MediaSourceInfo { MediaStreams = [] });
        await lookup;
        Assert.Same(replace ? next : null, session.NowPlayingItem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateReportsFromEarlierPlaybackCannotReplaceOrClearActivePlayback(bool sameRecording)
    {
        await using var manager = CreateSessionManager();
        var session = await CreateSession(manager);
        var queue = CreateQueue(2);
        var oldId = sameRecording ? queue[1].Id : queue[0].Id;
        var old = new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            PlaybackStartTimeTicks = 100,
            ItemId = oldId,
            Item = new BaseItemDto { Id = oldId },
            IsPaused = true
        };
        await manager.OnPlaybackStart(old);
        var current = new BaseItemDto { Id = queue[1].Id };
        await manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "B",
            PlaybackStartTimeTicks = 200,
            ItemId = current.Id,
            Item = current,
            PositionTicks = 500,
            IsPaused = true,
            PlaylistItemId = queue[1].PlaylistItemId,
            NowPlayingQueue = queue
        });

        session.NowPlayingQueue = queue;
        await manager.OnPlaybackProgress(old, true);
        await manager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            PlaybackStartTimeTicks = 100,
            ItemId = oldId,
            Item = old.Item,
            NowPlayingQueue = []
        });
        await manager.OnPlaybackStopped(new PlaybackStopInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            ItemId = oldId,
            NowPlayingQueue = []
        });

        Assert.Same(current, session.NowPlayingItem);
        Assert.Equal(500L, session.PlayState.PositionTicks);
        Assert.Equal(queue, session.NowPlayingQueue);
        Assert.Equal(queue[1].PlaylistItemId, session.PlaylistItemId);
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = "B" });
        Assert.Null(session.NowPlayingItem);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(100L)]
    public async Task RetiredProgressCannotTakeBackPlaybackWithoutANewStart(long clock)
    {
        await using var manager = CreateSessionManager();
        var session = await CreateSession(manager);

        Task Start(string id) => manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = id,
            PlaybackStartTimeTicks = clock,
            IsPaused = true
        });

        Task Progress(string id, long ticks) => manager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = id,
            PlaybackStartTimeTicks = clock,
            PositionTicks = ticks,
            IsPaused = true
        });

        await Start("A");
        await Progress("B", 500);
        Assert.Equal(500L, session.PlayState.PositionTicks);
        await Start("C");
        await Progress("C", 600);
        await Progress("B", 300);
        await Progress("A", 700);
        Assert.Equal(600L, session.PlayState.PositionTicks);

        await Progress("C", 200);
        Assert.Equal(200L, session.PlayState.PositionTicks);
        await Start("B");
        await Progress("B", 100);
        Assert.Equal(100L, session.PlayState.PositionTicks);
        await Progress("C", 800);
        Assert.Equal(100L, session.PlayState.PositionTicks);
    }

    [Fact]
    public async Task StoppingAutomaticProgressDoesNotReleasePlaybackOwnership()
    {
        await using var manager = CreateSessionManager();
        var session = await CreateSession(manager);
        await manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "current",
            PositionTicks = 500,
            IsPaused = true
        });

        session.StopAutomaticProgress();
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = "previous" });
        Assert.Equal(500L, session.PlayState.PositionTicks);

        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = "current" });
        Assert.Null(session.PlayState.PositionTicks);
    }

    [Theory]
    [InlineData("B", 100L)]
    [InlineData("B", 200L)]
    [InlineData(null, 100L)]
    public async Task StreamChangeWithoutStartAcceptsNewOrLegacyStop(string? stopId, long startTicks)
    {
        await using var manager = CreateSessionManager();
        var session = await CreateSession(manager);
        await manager.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            PlaySessionId = "A",
            PlaybackStartTimeTicks = 100,
            IsPaused = true
        });
        await manager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            SessionId = session.Id,
            PlaySessionId = "B",
            PlaybackStartTimeTicks = startTicks,
            PositionTicks = 500,
            IsPaused = true
        });
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = "A" });
        Assert.Equal(500L, session.PlayState.PositionTicks);
        await manager.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = stopId });
        Assert.Null(session.PlayState.PositionTicks);
    }

    private static Emby.Server.Implementations.Session.SessionManager CreateSessionManager(
        ILibraryManager? libraryManager = null,
        IDtoService? dtoService = null,
        IMediaSourceManager? mediaSourceManager = null,
        IEventManager? eventManager = null)
    {
        var configManager = new Mock<IServerConfigurationManager>();
        configManager.Setup(x => x.Configuration).Returns(new ServerConfiguration());

        return new(
            NullLogger<Emby.Server.Implementations.Session.SessionManager>.Instance,
            eventManager ?? Mock.Of<IEventManager>(),
            Mock.Of<IUserDataManager>(),
            configManager.Object,
            libraryManager ?? Mock.Of<ILibraryManager>(),
            Mock.Of<IUserManager>(),
            Mock.Of<IMusicManager>(),
            dtoService ?? Mock.Of<IDtoService>(),
            Mock.Of<IImageProcessor>(),
            Mock.Of<IServerApplicationHost>(),
            Mock.Of<IDeviceManager>(),
            mediaSourceManager ?? Mock.Of<IMediaSourceManager>(),
            Mock.Of<IHostApplicationLifetime>());
    }

    private static Task<SessionInfo> CreateSession(Emby.Server.Implementations.Session.SessionManager sessionManager)
        => sessionManager.LogSessionActivity(
            "Test Client",
            "1.0.0",
            "test-device",
            "Test Device",
            "127.0.0.1",
            null);

    private static QueueItem[] CreateQueue(int count)
        => Enumerable.Range(0, count)
            .Select(i => new QueueItem
            {
                Id = Guid.NewGuid(),
                PlaylistItemId = "playlistItem" + i
            })
            .ToArray();
}
