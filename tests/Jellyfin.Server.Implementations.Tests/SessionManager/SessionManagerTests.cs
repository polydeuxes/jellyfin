using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using AutoFixture.AutoMoq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.MediaEncoding.Transcoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.SessionManager;

public class SessionManagerTests
{
    [Fact]
    public async Task TranscodeStatus_IsolatedForTwoUsersWithTheSameDeviceId()
    {
        var first = new User("first", "default", "default");
        var second = new User("second", "default", "default");
        await using var sessions = CreateSessionManager(first, second);
        var a = await LogSessionActivity(sessions, first);
        var b = await LogSessionActivity(sessions, second);
        Assert.Equal(a.DeviceId, b.DeviceId);
        Assert.NotEqual(a.Id, b.Id);
        using var manager = CreateTranscodeManager(sessions);

        using var firstState = CreateStream(manager, TranscodingJobType.Hls, first, a.DeviceId, "first", 64000, Guid.NewGuid());
        using var firstWorker = Begin(manager, firstState, "one", TranscodingJobType.Hls);
        using var secondState = CreateStream(manager, TranscodingJobType.Hls, second, b.DeviceId, "second", 192000, Guid.NewGuid());
        using var secondWorker = Begin(manager, secondState, "two", TranscodingJobType.Hls);
        Assert.Equal(64000, a.TranscodingInfo?.Bitrate);
        Assert.Equal(192000, b.TranscodingInfo?.Bitrate);

        var itemId = Guid.NewGuid();
        await sessions.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = a.Id,
            ItemId = itemId,
            Item = new BaseItemDto { Id = itemId },
            PlaySessionId = "direct",
            PlayMethod = PlayMethod.DirectPlay,
            IsPaused = true
        });
        Assert.Null(a.TranscodingInfo);
        Assert.Equal(192000, b.TranscodingInfo?.Bitrate);
    }

    [Fact]
    public async Task TranscodeStatus_RequiresAnUnambiguousClient()
    {
        var user = new User("viewer", "default", "default");
        await using var sessions = CreateSessionManager(user);
        var web = await LogSessionActivity(sessions, user);
        var tv = await sessions.LogSessionActivity("TV", "1.0", web.DeviceId, "TV", "127.0.0.1", user);
        using var manager = CreateTranscodeManager(sessions);
        const TranscodingJobType type = TranscodingJobType.Hls;
        var itemId = Guid.NewGuid();
        using var state = CreateStream(manager, type, user, web.DeviceId, "first", 64000, itemId);
        state.ClientName = tv.Client;
        using var worker = Begin(manager, state, "tv", type);
        using var ambiguous = CreateStream(manager, type, user, web.DeviceId, "second", 192000, itemId);
        using var unknown = Begin(manager, ambiguous, "unknown", type);
        Assert.Null(web.TranscodingInfo);
        Assert.Equal(64000, tv.TranscodingInfo?.Bitrate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStart_DoesNotRemoveOrClearReplacement(bool reusePath)
    {
        var user = new User("viewer", "default", "default");
        await using var sessions = CreateSessionManager(user);
        var session = await LogSessionActivity(sessions, user);
        using var manager = CreateTranscodeManager(sessions);
        const TranscodingJobType type = TranscodingJobType.Hls;

        var itemId = Guid.NewGuid();
        using var firstState = CreateStream(manager, type, user, session.DeviceId, "first", 64000, itemId);
        using var first = Begin(manager, firstState, "worker-A", type);
        if (reusePath)
        {
            await manager.KillTranscodingJobs(session.DeviceId, "first", _ => false);
        }

        using var currentState = CreateStream(manager, type, user, session.DeviceId, reusePath ? "first" : "second", 192000, itemId);
        using var current = Begin(manager, currentState, "worker-B", type, reusePath ? first.Path : null);
        Assert.Equal(192000, session.TranscodingInfo?.Bitrate);

        // Deliver the first launch failure only after the replacement has registered.
        var fail = typeof(TranscodeManager).GetMethod("OnTranscodeFailedToStart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        fail.Invoke(manager, [first]);

        Assert.Same(current, manager.GetTranscodingJob(current.Path!, type));
        if (!reusePath)
        {
            Assert.Null(manager.GetTranscodingJob("first"));
        }

        Assert.Equal(192000, session.TranscodingInfo?.Bitrate);
        manager.ReportTranscodingProgress(current, currentState, null, null, null, null, 160000);
        Assert.Equal(160000, session.TranscodingInfo?.Bitrate);

        fail.Invoke(manager, [current]);
        Assert.Null(manager.GetTranscodingJob(current.Path!, type));
        Assert.Null(session.TranscodingInfo);
        manager.ReportTranscodingProgress(current, currentState, null, null, null, null, 96000);
        Assert.Null(session.TranscodingInfo);
    }

    [Theory]
    [InlineData(TranscodingJobType.Hls, "delivery-A", false, false)]
    [InlineData(TranscodingJobType.Hls, "delivery-B", false, false)]
    [InlineData(TranscodingJobType.Progressive, "delivery-B", false, false)]
    [InlineData(TranscodingJobType.Hls, "delivery-B", true, false)]
    [InlineData(TranscodingJobType.Hls, "delivery-B", false, true)]
    [InlineData(TranscodingJobType.Progressive, "delivery-B", false, true)]
    [InlineData(TranscodingJobType.Hls, "delivery-B", true, true)]
    public async Task LateWorkerExit_PreservesReplacementStatus(TranscodingJobType type, string replacementId, bool direct, bool differentRecording)
    {
        var user = new User("viewer", "default", "default");
        await using var sessions = CreateSessionManager(user);
        var session = await LogSessionActivity(sessions, user);
        using var manager = CreateTranscodeManager(sessions);
        var itemId = Guid.NewGuid();

        var oldItemId = differentRecording ? Guid.NewGuid() : itemId;
        using var oldState = CreateStream(manager, type, user, session.DeviceId, "delivery-A", 64000, oldItemId);
        using var old = Begin(manager, oldState, "worker-A", type);
        Assert.Equal(64000, session.TranscodingInfo?.Bitrate);
        if (differentRecording)
        {
            await sessions.OnPlaybackStart(new PlaybackStartInfo
            {
                SessionId = session.Id,
                ItemId = oldItemId,
                Item = new BaseItemDto { Id = oldItemId },
                PlaySessionId = "delivery-A",
                PlayMethod = PlayMethod.Transcode,
                IsPaused = true
            });
            Assert.Equal(oldItemId, session.NowPlayingItem.Id);
        }

        if (replacementId == old.PlaySessionId)
        {
            // HLS seeks retire the old worker before registering its replacement.
            await manager.KillTranscodingJobs(session.DeviceId, replacementId, _ => false);
            Assert.Null(manager.GetTranscodingJob(replacementId));
            Assert.True(old.CancellationTokenSource!.IsCancellationRequested);
        }

        using var nextState = CreateStream(manager, type, user, session.DeviceId, replacementId, 192000, itemId);
        using var next = direct ? null : Begin(manager, nextState, "worker-B", type);
        await sessions.OnPlaybackStart(new PlaybackStartInfo
        {
            SessionId = session.Id,
            ItemId = itemId,
            Item = new BaseItemDto { Id = itemId },
            PlaySessionId = replacementId,
            IsPaused = true,
            PlayMethod = direct ? PlayMethod.DirectPlay : PlayMethod.Transcode
        });
        int? expected = direct ? null : 192000;
        Assert.Equal(expected, session.TranscodingInfo?.Bitrate);

        // OnFfMpegProcessExited publishes this final report after marking the job exited.
        old.HasExited = true;
        manager.ReportTranscodingProgress(old, oldState, null, null, null, null, null);
        Assert.Equal(expected, session.TranscodingInfo?.Bitrate);
        Assert.Equal(itemId, session.NowPlayingItem.Id);
        if (next is not null)
        {
            Assert.Same(next, manager.GetTranscodingJob("worker-B", type));
            manager.ReportTranscodingProgress(next, nextState, null, null, null, null, 160000);
            Assert.Equal(160000, session.TranscodingInfo?.Bitrate);
            await sessions.OnPlaybackStopped(new PlaybackStopInfo { SessionId = session.Id, PlaySessionId = replacementId, ItemId = itemId });
            Assert.Null(session.TranscodingInfo);
            manager.ReportTranscodingProgress(next, nextState, null, null, null, null, 96000);
            Assert.Null(session.TranscodingInfo);
        }
    }

    [Theory]
    [InlineData("", typeof(ArgumentException))]
    [InlineData(null, typeof(ArgumentNullException))]
    public async Task GetAuthorizationToken_Should_ThrowException(string? deviceId, Type exceptionType)
    {
        await using var sessionManager = new Emby.Server.Implementations.Session.SessionManager(
            NullLogger<Emby.Server.Implementations.Session.SessionManager>.Instance,
            Mock.Of<IEventManager>(),
            Mock.Of<IUserDataManager>(),
            Mock.Of<IServerConfigurationManager>(),
            Mock.Of<ILibraryManager>(),
            Mock.Of<IUserManager>(),
            Mock.Of<IMusicManager>(),
            Mock.Of<IDtoService>(),
            Mock.Of<IImageProcessor>(),
            Mock.Of<IServerApplicationHost>(),
            Mock.Of<IDeviceManager>(),
            Mock.Of<IMediaSourceManager>(),
            Mock.Of<IHostApplicationLifetime>());

        await Assert.ThrowsAsync(exceptionType, () => sessionManager.GetAuthorizationToken(
            new User("test", "default", "default"),
            deviceId,
            "app_name",
            "0.0.0",
            "device_name"));
    }

    [Theory]
    [MemberData(nameof(AuthenticateNewSessionInternal_Exception_TestData))]
    public async Task AuthenticateNewSessionInternal_Should_ThrowException(AuthenticationRequest authenticationRequest, Type exceptionType)
    {
        await using var sessionManager = new Emby.Server.Implementations.Session.SessionManager(
            NullLogger<Emby.Server.Implementations.Session.SessionManager>.Instance,
            Mock.Of<IEventManager>(),
            Mock.Of<IUserDataManager>(),
            Mock.Of<IServerConfigurationManager>(),
            Mock.Of<ILibraryManager>(),
            Mock.Of<IUserManager>(),
            Mock.Of<IMusicManager>(),
            Mock.Of<IDtoService>(),
            Mock.Of<IImageProcessor>(),
            Mock.Of<IServerApplicationHost>(),
            Mock.Of<IDeviceManager>(),
            Mock.Of<IMediaSourceManager>(),
            Mock.Of<IHostApplicationLifetime>());

        await Assert.ThrowsAsync(exceptionType, () => sessionManager.AuthenticateNewSessionInternal(authenticationRequest, false));
    }

    public static TheoryData<AuthenticationRequest, Type> AuthenticateNewSessionInternal_Exception_TestData()
    {
        var data = new TheoryData<AuthenticationRequest, Type>
        {
            {
                new AuthenticationRequest { App = string.Empty, DeviceId = "device_id", DeviceName = "device_name", AppVersion = "app_version" },
                typeof(ArgumentException)
            },
            {
                new AuthenticationRequest { App = null, DeviceId = "device_id", DeviceName = "device_name", AppVersion = "app_version" },
                typeof(ArgumentNullException)
            },
            {
                new AuthenticationRequest { App = "app_name", DeviceId = string.Empty, DeviceName = "device_name", AppVersion = "app_version" },
                typeof(ArgumentException)
            },
            {
                new AuthenticationRequest { App = "app_name", DeviceId = null, DeviceName = "device_name", AppVersion = "app_version" },
                typeof(ArgumentNullException)
            },
            {
                new AuthenticationRequest { App = "app_name", DeviceId = "device_id", DeviceName = string.Empty, AppVersion = "app_version" },
                typeof(ArgumentException)
            },
            {
                new AuthenticationRequest { App = "app_name", DeviceId = "device_id", DeviceName = null, AppVersion = "app_version" },
                typeof(ArgumentNullException)
            },
            {
                new AuthenticationRequest { App = "app_name", DeviceId = "device_id", DeviceName = "device_name", AppVersion = string.Empty },
                typeof(ArgumentException)
            },
            {
                new AuthenticationRequest { App = "app_name", DeviceId = "device_id", DeviceName = "device_name", AppVersion = null },
                typeof(ArgumentNullException)
            }
        };

        return data;
    }

    [Fact]
    public async Task SendMessageCommand_Should_ThrowSecurityException_WhenControllingAnotherUsersSession()
    {
        var victim = new User("victim", "default", "default");
        var attacker = new User("attacker", "default", "default");
        await using var sessionManager = CreateSessionManager(victim, attacker);

        var victimSession = await LogSessionActivity(sessionManager, victim);
        var attackerSession = await LogSessionActivity(sessionManager, attacker);

        await Assert.ThrowsAsync<SecurityException>(() => sessionManager.SendMessageCommand(
            attackerSession.Id,
            victimSession.Id,
            new MessageCommand { Header = "Custom Message", Text = "test exploit!" },
            CancellationToken.None));
    }

    [Fact]
    public async Task SendMessageCommand_Should_Succeed_WhenAllowedToControlOtherUsers()
    {
        var victim = new User("victim", "default", "default");
        var attacker = new User("controller", "default", "default");
        attacker.SetPermission(PermissionKind.EnableRemoteControlOfOtherUsers, true);
        await using var sessionManager = CreateSessionManager(victim, attacker);

        var victimSession = await LogSessionActivity(sessionManager, victim);
        var controllingSession = await LogSessionActivity(sessionManager, attacker);

        await sessionManager.SendMessageCommand(
            controllingSession.Id,
            victimSession.Id,
            new MessageCommand { Header = "Custom Message", Text = "hello" },
            CancellationToken.None);
    }

    [Fact]
    public async Task LogSessionActivity_Should_NotReuseAnotherUsersSession()
    {
        var victim = new User("victim", "default", "default");
        var attacker = new User("attacker", "default", "default");
        await using var sessionManager = CreateSessionManager(victim, attacker);

        // Client name and device id are attacker controlled, so they must not identify a session on their own.
        var victimSession = await LogSessionActivity(sessionManager, victim);
        var attackerSession = await LogSessionActivity(sessionManager, attacker);

        Assert.NotEqual(victimSession.Id, attackerSession.Id);
        Assert.Equal(victim.Id, victimSession.UserId);
    }

    [Fact]
    public async Task AddAdditionalUser_Should_ThrowSecurityException_WhenAttachingAnotherUser()
    {
        var attacker = new User("attacker", "default", "default");
        var victim = new User("victim", "default", "default");
        await using var sessionManager = CreateSessionManager(victim, attacker);

        var attackerSession = await LogSessionActivity(sessionManager, attacker);

        Assert.Throws<SecurityException>(() => sessionManager.AddAdditionalUser(attackerSession.Id, attackerSession.Id, victim.Id));
    }

    [Fact]
    public async Task AddAdditionalUser_Should_Succeed_WhenCallerIsAdministrator()
    {
        var admin = new User("admin", "default", "default");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var guest = new User("guest", "default", "default");
        await using var sessionManager = CreateSessionManager(admin, guest);

        var adminSession = await LogSessionActivity(sessionManager, admin);

        sessionManager.AddAdditionalUser(adminSession.Id, adminSession.Id, guest.Id);

        Assert.Contains(adminSession.AdditionalUsers, i => i.UserId.Equals(guest.Id));
    }

    [Fact]
    public async Task RemoveAdditionalUser_Should_ThrowSecurityException_WhenModifyingAnotherUsersSession()
    {
        var victim = new User("victim", "default", "default");
        var attacker = new User("attacker", "default", "default");
        await using var sessionManager = CreateSessionManager(victim, attacker);

        var victimSession = await LogSessionActivity(sessionManager, victim);
        var attackerSession = await LogSessionActivity(sessionManager, attacker);

        Assert.Throws<SecurityException>(() => sessionManager.RemoveAdditionalUser(attackerSession.Id, victimSession.Id, attacker.Id));
    }

    [Fact]
    public async Task ReportCapabilities_Should_ThrowSecurityException_WhenReportingForAnotherUsersSession()
    {
        var victim = new User("victim", "default", "default");
        var attacker = new User("attacker", "default", "default");
        await using var sessionManager = CreateSessionManager(victim, attacker);

        var victimSession = await LogSessionActivity(sessionManager, victim);
        var attackerSession = await LogSessionActivity(sessionManager, attacker);

        Assert.Throws<SecurityException>(() => sessionManager.ReportCapabilities(attackerSession.Id, victimSession.Id, new ClientCapabilities()));
    }

    private static TranscodeManager CreateTranscodeManager(ISessionManager sessions)
    {
        var config = new Mock<IServerConfigurationManager>();
        config.Setup(x => x.GetConfiguration("encoding"))
            .Returns(new EncodingOptions { TranscodingTempPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) });
        config.SetupGet(x => x.CommonApplicationPaths).Returns(Mock.Of<IApplicationPaths>());
        var fixture = new Fixture().Customize(new AutoMoqCustomization());
        fixture.Inject(config.Object);
        fixture.Inject<ISessionManager>(sessions);
        fixture.Inject<ILoggerFactory>(NullLoggerFactory.Instance);
        fixture.Inject(fixture.Create<EncodingHelper>());
        return fixture.Create<TranscodeManager>();
    }

    private static StreamState CreateStream(TranscodeManager manager, TranscodingJobType type, User user, string deviceId, string delivery, int rate, Guid itemId)
        => new(Mock.Of<IMediaSourceManager>(), type, manager)
        {
            User = user,
            Request = new StreamingRequestDto { DeviceId = deviceId, PlaySessionId = delivery, Id = itemId },
            MediaSource = new MediaSourceInfo { Id = itemId.ToString("N") },
            OutputAudioBitrate = rate
        };

    // Register the real jobs without launching FFmpeg, and control exit ordering explicitly.
    private static TranscodingJob Begin(TranscodeManager manager, StreamState state, string id, TranscodingJobType type, string? path = null)
        => (TranscodingJob)typeof(TranscodeManager)
            .GetMethod("OnTranscodeBeginning", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [path ?? id, state.Request.PlaySessionId, null, id, type, new Process(), state.Request.DeviceId, state, new CancellationTokenSource()])!;

    private static Emby.Server.Implementations.Session.SessionManager CreateSessionManager(params User[] users)
    {
        var userManager = new Mock<IUserManager>();
        foreach (var user in users)
        {
            userManager.Setup(i => i.GetUserById(user.Id)).Returns(user);
        }

        var configuration = new Mock<IServerConfigurationManager>();
        configuration.Setup(c => c.Configuration).Returns(new ServerConfiguration());
        return new Emby.Server.Implementations.Session.SessionManager(
            NullLogger<Emby.Server.Implementations.Session.SessionManager>.Instance,
            Mock.Of<IEventManager>(),
            Mock.Of<IUserDataManager>(),
            configuration.Object,
            Mock.Of<ILibraryManager>(),
            userManager.Object,
            Mock.Of<IMusicManager>(),
            Mock.Of<IDtoService>(),
            Mock.Of<IImageProcessor>(),
            Mock.Of<IServerApplicationHost>(),
            Mock.Of<IDeviceManager>(),
            Mock.Of<IMediaSourceManager>(),
            Mock.Of<IHostApplicationLifetime>());
    }

    // All sessions are logged with the same client and device id on purpose, those values are taken
    // from the request headers and are not bound to the access token of the calling user.
    private static Task<SessionInfo> LogSessionActivity(ISessionManager sessionManager, User user)
        => sessionManager.LogSessionActivity("Jellyfin Web", "1.0.0", "victim-tv-01", "device_name", "127.0.0.1", user);
}
