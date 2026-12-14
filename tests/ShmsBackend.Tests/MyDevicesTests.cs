using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// My Devices (14 Dec 2026): list of open sessions, sign out one / all others / everywhere, the new-device check
/// behind the email and bell notification, and the 90-day clean-up. In-memory database only.
/// </summary>
public class MyDevicesTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    private static ShmsDbContext NewContext() => new(new DbContextOptionsBuilder<ShmsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    /// <summary>A store whose "current request" comes from the given device id and browser.</summary>
    private static SessionStore Store(ShmsDbContext db, string? deviceId, string userAgent = "Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36")
    {
        var ctx = new DefaultHttpContext();
        if (deviceId != null) ctx.Request.Headers["X-Device-Id"] = deviceId;
        ctx.Request.Headers.UserAgent = userAgent;
        var http = new Mock<IHttpContextAccessor>();
        http.Setup(h => h.HttpContext).Returns(ctx);
        return new SessionStore(db, new MemoryCache(new MemoryCacheOptions()), Mock.Of<ISecurityEventService>(), http.Object) { Clock = () => T0 };
    }

    private static async Task<NewSession> SignIn(ShmsDbContext db, Guid user, string? deviceId, string kind = SessionKinds.Portal)
    {
        var n = await Store(db, deviceId).CreateAsync(user, kind, keepSignedIn: true);
        await db.SaveChangesAsync();
        return n;
    }

    // ---- new device ----

    [Fact]
    public async Task An_accounts_very_first_sign_in_is_not_a_new_device()
        => Assert.False((await SignIn(NewContext(), Guid.NewGuid(), "laptop-1")).IsNewDevice);

    [Fact]
    public async Task Signing_in_again_on_the_same_device_is_not_new()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        await SignIn(db, user, "laptop-1");
        Assert.False((await SignIn(db, user, "laptop-1")).IsNewDevice);
    }

    [Fact]
    public async Task Signing_in_again_on_the_same_device_ends_that_devices_earlier_session()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        var first = await SignIn(db, user, "phone-1");
        var laptop = await SignIn(db, user, "laptop-1");
        var second = await SignIn(db, user, "phone-1");

        var list = await Store(db, null).ListOpenAsync(user, SessionKinds.Portal);

        Assert.Equal(2, list.Count);
        Assert.DoesNotContain(list, s => s.Id == first.SessionId);
        Assert.Contains(list, s => s.Id == second.SessionId);
        Assert.Contains(list, s => s.Id == laptop.SessionId);
        Assert.Equal(SessionEndReasons.SignedInAgain, (await db.UserSessions.FindAsync(first.SessionId))!.RevokedReason);
    }

    [Fact]
    public async Task A_device_the_account_never_used_is_new()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        await SignIn(db, user, "laptop-1");
        var phone = await SignIn(db, user, "phone-1");
        Assert.True(phone.IsNewDevice);
        Assert.Equal("Chrome on Windows", phone.DeviceName);
    }

    [Fact]
    public async Task A_device_used_before_still_is_not_new_after_its_session_ended()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        await SignIn(db, user, "laptop-1");
        var phone = await SignIn(db, user, "phone-1");
        await Store(db, null).EndAsync(phone.SessionId, user, SessionEndReasons.Logout);
        Assert.False((await SignIn(db, user, "phone-1")).IsNewDevice);
    }

    [Fact]
    public async Task No_device_id_never_counts_as_new()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        await SignIn(db, user, "laptop-1");
        Assert.False((await SignIn(db, user, null)).IsNewDevice);
    }

    [Fact]
    public async Task Staff_and_client_accounts_are_judged_separately()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        await SignIn(db, user, "laptop-1", SessionKinds.Admin);
        Assert.False((await SignIn(db, user, "phone-1", SessionKinds.Portal)).IsNewDevice);   // first client sign-in
    }

    // ---- list and sign out ----

    [Fact]
    public async Task The_list_shows_only_open_sessions_of_that_person()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        var a = await SignIn(db, user, "laptop-1");
        var b = await SignIn(db, user, "phone-1");
        await SignIn(db, Guid.NewGuid(), "someone-else");
        await Store(db, null).EndAsync(b.SessionId, user, SessionEndReasons.Logout);

        var list = await Store(db, null).ListOpenAsync(user, SessionKinds.Portal);

        Assert.Single(list);
        Assert.Equal(a.SessionId, list[0].Id);
    }

    [Fact]
    public async Task Sign_out_all_others_keeps_this_device()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        var here = await SignIn(db, user, "laptop-1");
        await SignIn(db, user, "phone-1");
        await SignIn(db, user, "tablet-1");
        var store = Store(db, null);

        var count = await store.EndOthersAsync(user, SessionKinds.Portal, here.SessionId, SessionEndReasons.SignedOutFromMyDevices);

        Assert.Equal(2, count);
        var open = await store.ListOpenAsync(user, SessionKinds.Portal);
        Assert.Single(open);
        Assert.Equal(here.SessionId, open[0].Id);
    }

    [Fact]
    public void The_view_marks_this_device_and_never_includes_tokens()
    {
        var s = new UserSession { Id = Guid.NewGuid(), DeviceName = null, TokenHash = "secret", PreviousTokenHash = "old", DeviceId = "dev" };
        var json = System.Text.Json.JsonSerializer.Serialize(MyDevicesView.Map(s, s.Id));
        Assert.Contains("\"IsThisDevice\":true", json);
        Assert.Contains("Unknown device", json);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("\"DeviceId\"", json);
    }

    // ---- clean-up ----

    [Fact]
    public async Task Clean_up_removes_only_sessions_that_ended_long_ago()
    {
        using var db = NewContext();
        var user = Guid.NewGuid();
        db.UserSessions.AddRange(
            new UserSession { Id = Guid.NewGuid(), UserId = user, UserKind = "Portal", TokenHash = "a", ExpiresAt = T0.AddDays(-100) },                               // timed out long ago
            new UserSession { Id = Guid.NewGuid(), UserId = user, UserKind = "Portal", TokenHash = "b", ExpiresAt = T0.AddDays(10), RevokedAt = T0.AddDays(-95) },      // signed out long ago
            new UserSession { Id = Guid.NewGuid(), UserId = user, UserKind = "Portal", TokenHash = "c", ExpiresAt = T0.AddDays(10), RevokedAt = T0.AddDays(-5) },       // signed out recently
            new UserSession { Id = Guid.NewGuid(), UserId = user, UserKind = "Portal", TokenHash = "d", ExpiresAt = T0.AddDays(20) });                                 // open
        db.SaveChanges();

        var removed = await Store(db, null).PruneEndedBeforeAsync(T0 - SessionCleanupSchedulerService.KeepEndedFor);

        Assert.Equal(2, removed);
        Assert.Equal(new[] { "c", "d" }, await db.UserSessions.Select(s => s.TokenHash).OrderBy(x => x).ToArrayAsync());
    }

    // ---- the alert itself ----

    private static (NewDeviceAlert alert, Mock<IEmailService> email, Mock<INotificationService> bell) Alert()
    {
        var email = new Mock<IEmailService>();
        var bell = new Mock<INotificationService>();
        var urls = new Mock<IFrontendUrlService>();
        urls.Setup(u => u.GetBaseUrl()).Returns("https://staff.test");
        urls.Setup(u => u.GetPortalBaseUrl()).Returns("https://portal.test/");
        return (new NewDeviceAlert(email.Object, bell.Object, urls.Object, NullLogger<NewDeviceAlert>.Instance), email, bell);
    }

    [Fact]
    public async Task A_new_device_gets_an_email_with_the_right_link_and_a_bell_notification()
    {
        var (alert, email, bell) = Alert();
        var user = Guid.NewGuid();
        var session = new NewSession(Guid.NewGuid(), "raw", T0, IsNewDevice: true, DeviceName: "Chrome on Android", IpAddress: "1.2.3.4");

        await alert.SendAsync(user, "t@test", "Tess", isPortalUser: true, session);

        email.Verify(e => e.SendNewDeviceSignInEmailAsync("t@test", "Tess",
            It.Is<NewDeviceSignInEmail>(d => d.DeviceName == "Chrome on Android" && d.Ip == "1.2.3.4"
                && d.ChangePasswordUrl == "https://portal.test/public/forgot-password"),
            user.ToString(), true), Times.Once);
        bell.Verify(b => b.SendForcedToUserAsync(user.ToString(), It.Is<string>(m => m.Contains("Chrome on Android")), "security",
            It.IsAny<string?>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task Staff_get_the_staff_forgot_password_link()
    {
        var (alert, email, _) = Alert();
        await alert.SendAsync(Guid.NewGuid(), "s@test", "Sam", isPortalUser: false,
            new NewSession(Guid.NewGuid(), "raw", T0, IsNewDevice: true, DeviceName: "Edge on Windows"));
        email.Verify(e => e.SendNewDeviceSignInEmailAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.Is<NewDeviceSignInEmail>(d => d.ChangePasswordUrl == "https://staff.test/forgot-password"),
            It.IsAny<string?>(), false), Times.Once);
    }

    [Fact]
    public async Task A_known_device_sends_nothing()
    {
        var (alert, email, bell) = Alert();
        await alert.SendAsync(Guid.NewGuid(), "t@test", "Tess", true, new NewSession(Guid.NewGuid(), "raw", T0, IsNewDevice: false));
        email.VerifyNoOtherCalls();
        bell.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_failing_email_never_stops_the_sign_in_or_the_notification()
    {
        var (alert, email, bell) = Alert();
        email.Setup(e => e.SendNewDeviceSignInEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<NewDeviceSignInEmail>(),
            It.IsAny<string?>(), It.IsAny<bool>())).ThrowsAsync(new Exception("Resend down"));

        await alert.SendAsync(Guid.NewGuid(), "t@test", "Tess", true, new NewSession(Guid.NewGuid(), "raw", T0, IsNewDevice: true, DeviceName: "x"));

        bell.Verify(b => b.SendForcedToUserAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>()), Times.Once);
    }
}
