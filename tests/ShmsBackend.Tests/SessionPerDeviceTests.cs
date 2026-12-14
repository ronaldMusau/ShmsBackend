using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ShmsBackend.Api.Common;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Models.DTOs.PortalAuth;
using ShmsBackend.Api.Services.Agreements;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.PortalAuth;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Repositories;
using Xunit;
using FrontendUrls = ShmsBackend.Api.Services.Common.IFrontendUrlService;

namespace ShmsBackend.Tests;

/// <summary>
/// Sessions per device (13 Dec 2026): several devices signed in at once; client 2 hours or 30 days with "Keep me signed in";
/// staff always 8 hours; renewals never push the end time back; a copied token ends the session; ending all ends every device.
/// In-memory database only.
/// </summary>
public class SessionPerDeviceTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);

    private static ShmsDbContext NewContext() => new(new DbContextOptionsBuilder<ShmsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static SessionStore Store(ShmsDbContext db, Mock<ISecurityEventService>? events = null, Func<DateTime>? clock = null)
    {
        var s = new SessionStore(db, new MemoryCache(new MemoryCacheOptions()), (events ?? new Mock<ISecurityEventService>()).Object);
        s.Clock = clock ?? (() => T0);
        return s;
    }

    private static async Task<NewSession> SignIn(ShmsDbContext db, SessionStore store, Guid userId, string kind, bool keep)
    {
        var n = await store.CreateAsync(userId, kind, keep);
        await db.SaveChangesAsync();
        return n;
    }

    // ---- lengths ----

    [Fact]
    public async Task Client_without_keep_signed_in_ends_two_hours_after_sign_in()
    {
        using var db = NewContext();
        var n = await SignIn(db, Store(db), Guid.NewGuid(), SessionKinds.Portal, keep: false);
        Assert.Equal(T0.AddHours(2), n.ExpiresAt);
    }

    [Fact]
    public async Task Client_with_keep_signed_in_lasts_thirty_days()
    {
        using var db = NewContext();
        var n = await SignIn(db, Store(db), Guid.NewGuid(), SessionKinds.Portal, keep: true);
        Assert.Equal(T0.AddDays(30), n.ExpiresAt);
        Assert.True((await db.UserSessions.SingleAsync()).KeepSignedIn);
    }

    [Fact]
    public async Task Staff_always_get_eight_hours_even_if_keep_signed_in_is_sent()
    {
        using var db = NewContext();
        var n = await SignIn(db, Store(db), Guid.NewGuid(), SessionKinds.Admin, keep: true);
        Assert.Equal(T0.AddHours(8), n.ExpiresAt);
        Assert.False((await db.UserSessions.SingleAsync()).KeepSignedIn);
    }

    [Fact]
    public async Task Lengths_come_from_security_thresholds_when_set()
    {
        using var db = NewContext();
        db.SecuritySettings.Add(new SecuritySettings { Id = 1, ClientSessionMinutes = 10, ClientKeepSignedInDays = 7, StaffSessionMinutes = 60 });
        db.SaveChanges();
        var store = Store(db);
        Assert.Equal(T0.AddMinutes(10), (await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, false)).ExpiresAt);
        Assert.Equal(T0.AddDays(7), (await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, true)).ExpiresAt);
        Assert.Equal(T0.AddMinutes(60), (await SignIn(db, store, Guid.NewGuid(), SessionKinds.Admin, false)).ExpiresAt);
    }

    [Fact]
    public void A_missing_or_zero_setting_falls_back_to_the_default()
    {
        var l = SessionLengths.From(new SecuritySettings { ClientSessionMinutes = 0, ClientKeepSignedInDays = null, StaffSessionMinutes = null });
        Assert.Equal(120, l.ClientMinutes);
        Assert.Equal(30, l.ClientKeepDays);
        Assert.Equal(480, l.StaffMinutes);
    }

    // ---- renewal ----

    [Fact]
    public async Task Renewing_never_moves_the_end_time()
    {
        using var db = NewContext();
        var now = T0;
        var store = Store(db, clock: () => now);
        var n = await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, keep: false);

        now = T0.AddMinutes(90);
        var found = await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal);
        Assert.Equal(SessionLookupStatus.Ok, found.Status);
        store.Renew(found.Session!);
        await db.SaveChangesAsync();

        Assert.Equal(T0.AddHours(2), (await db.UserSessions.AsNoTracking().SingleAsync()).ExpiresAt);
    }

    [Fact]
    public async Task After_the_end_time_renewal_is_refused()
    {
        using var db = NewContext();
        var now = T0;
        var store = Store(db, clock: () => now);
        var n = await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, keep: false);

        now = T0.AddHours(2).AddSeconds(1);
        Assert.Equal(SessionLookupStatus.Expired, (await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal)).Status);
        Assert.False(await store.IsOpenAsync(n.SessionId));
    }

    [Fact]
    public async Task A_staff_token_is_not_accepted_as_a_client_token()
    {
        using var db = NewContext();
        var store = Store(db);
        var n = await SignIn(db, store, Guid.NewGuid(), SessionKinds.Admin, false);
        Assert.Equal(SessionLookupStatus.NotFound, (await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal)).Status);
    }

    // ---- several devices ----

    [Fact]
    public async Task Two_devices_signed_in_at_once_both_keep_renewing()
    {
        using var db = NewContext();
        var store = Store(db);
        var user = Guid.NewGuid();
        var laptop = await SignIn(db, store, user, SessionKinds.Portal, true);
        var phone = await SignIn(db, store, user, SessionKinds.Portal, true);

        foreach (var raw in new[] { laptop.RawToken, phone.RawToken })
        {
            var f = await store.FindForRenewalAsync(raw, SessionKinds.Portal);
            Assert.Equal(SessionLookupStatus.Ok, f.Status);
            store.Renew(f.Session!);
            await db.SaveChangesAsync();
        }
        Assert.Equal(2, await db.UserSessions.CountAsync(s => s.UserId == user && s.RevokedAt == null));
    }

    [Fact]
    public async Task Logging_out_on_one_device_leaves_the_other_signed_in()
    {
        using var db = NewContext();
        var store = Store(db);
        var user = Guid.NewGuid();
        var laptop = await SignIn(db, store, user, SessionKinds.Portal, true);
        var phone = await SignIn(db, store, user, SessionKinds.Portal, true);

        Assert.True(await store.EndAsync(laptop.SessionId, user, SessionEndReasons.Logout));

        Assert.False(await store.IsOpenAsync(laptop.SessionId));
        Assert.True(await store.IsOpenAsync(phone.SessionId));
        Assert.Equal(SessionLookupStatus.Revoked, (await store.FindForRenewalAsync(laptop.RawToken, SessionKinds.Portal)).Status);
        Assert.Equal(SessionLookupStatus.Ok, (await store.FindForRenewalAsync(phone.RawToken, SessionKinds.Portal)).Status);
    }

    [Fact]
    public async Task Logout_cannot_end_someone_elses_session()
    {
        using var db = NewContext();
        var store = Store(db);
        var n = await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, true);
        Assert.False(await store.EndAsync(n.SessionId, Guid.NewGuid(), SessionEndReasons.Logout));
        Assert.True(await store.IsOpenAsync(n.SessionId));
    }

    [Fact]
    public async Task Ending_all_sessions_signs_out_every_device_of_that_person_only()
    {
        using var db = NewContext();
        var store = Store(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var a = await SignIn(db, store, user, SessionKinds.Portal, true);
        var b = await SignIn(db, store, user, SessionKinds.Portal, false);
        var c = await SignIn(db, store, other, SessionKinds.Portal, true);

        var ended = await store.EndAllAsync(user, SessionKinds.Portal, SessionEndReasons.Deactivated);
        await db.SaveChangesAsync();

        Assert.Equal(2, ended);
        Assert.False(await store.IsOpenAsync(a.SessionId));
        Assert.False(await store.IsOpenAsync(b.SessionId));
        Assert.True(await store.IsOpenAsync(c.SessionId));
        Assert.All(await db.UserSessions.Where(s => s.UserId == user).ToListAsync(), s => Assert.Equal("Deactivated", s.RevokedReason));
    }

    // ---- copied tokens ----

    [Fact]
    public async Task An_old_token_used_again_ends_the_session_and_raises_an_alert()
    {
        using var db = NewContext();
        var events = new Mock<ISecurityEventService>();
        var now = T0;
        var store = Store(db, events, () => now);
        var n = await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, true);

        var f = await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal);
        var newRaw = store.Renew(f.Session!);
        await db.SaveChangesAsync();

        now = T0.AddMinutes(5);   // well past the two-tabs grace
        var again = await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal);

        Assert.Equal(SessionLookupStatus.Reused, again.Status);
        Assert.False(await store.IsOpenAsync(n.SessionId));
        Assert.Equal(SessionLookupStatus.Revoked, (await store.FindForRenewalAsync(newRaw, SessionKinds.Portal)).Status);
        events.Verify(e => e.RecordAsync("Access", "SessionTokenReuse", "High", It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), "UserSession", n.SessionId, false), Times.Once);
    }

    [Fact]
    public async Task Two_tabs_renewing_at_the_same_moment_do_not_end_the_session()
    {
        using var db = NewContext();
        var now = T0;
        var store = Store(db, clock: () => now);
        var n = await SignIn(db, store, Guid.NewGuid(), SessionKinds.Portal, true);

        var f = await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal);
        var newRaw = store.Renew(f.Session!);
        await db.SaveChangesAsync();

        now = T0.AddSeconds(3);
        Assert.Equal(SessionLookupStatus.JustRotated, (await store.FindForRenewalAsync(n.RawToken, SessionKinds.Portal)).Status);
        Assert.True(await store.IsOpenAsync(n.SessionId));
        Assert.Equal(SessionLookupStatus.Ok, (await store.FindForRenewalAsync(newRaw, SessionKinds.Portal)).Status);
    }

    // ---- through the real sign-in ----

    [Fact]
    public async Task Client_sign_in_with_keep_signed_in_ticked_gets_a_thirty_day_session()
    {
        using var db = NewContext();
        db.Landlords.Add(new Landlord
        {
            Id = Guid.NewGuid(), Email = "keep@portal.test", FirstName = "Keep", LastName = "Me", PortalUserType = PortalUserType.Landlord,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password123!", 4),
            IsActive = true, IsEmailVerified = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.SaveChanges();
        var tokens = new Mock<ITokenService>();
        tokens.Setup(t => t.GeneratePortalAccessToken(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<PortalUserType>(), It.IsAny<Guid?>())).Returns("access");
        var store = new SessionStore(db, new MemoryCache(new MemoryCacheOptions()), Mock.Of<ISecurityEventService>());
        var svc = new PortalAuthService(new UnitOfWork(db), tokens.Object, Mock.Of<IEmailService>(), Mock.Of<INotificationService>(),
            Mock.Of<ITokenBlacklistService>(), Mock.Of<FrontendUrls>(), Mock.Of<IWeeklyClientPasswordService>(), Mock.Of<IAgreementService>(),
            NullLogger<PortalAuthService>.Instance, Options.Create(new JwtOptions()), db, store, Mock.Of<INewDeviceAlert>());

        var result = await svc.LoginAsync(new PortalLoginDto
        {
            Email = "keep@portal.test", Password = "Password123!", PortalUserType = PortalUserType.Landlord, KeepSignedIn = true
        });

        Assert.True(result.Success, result.Message);
        var session = await db.UserSessions.AsNoTracking().SingleAsync();
        Assert.True(session.KeepSignedIn);
        Assert.InRange(session.ExpiresAt, DateTime.UtcNow.AddDays(30).AddMinutes(-1), DateTime.UtcNow.AddDays(30).AddMinutes(1));
        Assert.Equal(RefreshTokenHash.Of(result.Data!.RefreshToken), session.TokenHash);
        // The access token carries this session's id, so logout ends only this device.
        tokens.Verify(t => t.GeneratePortalAccessToken(session.UserId, It.IsAny<string>(), PortalUserType.Landlord, session.Id), Times.Once);
    }

    [Fact]
    public void Device_label_is_readable()
    {
        Assert.Equal("Chrome on Windows", DeviceLabel.From("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36"));
        Assert.Equal("Safari on iPhone", DeviceLabel.From("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1"));
        Assert.Null(DeviceLabel.From(null));
    }
}
