using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;
using FrontendUrls = ShmsBackend.Api.Services.Common.IFrontendUrlService;

namespace ShmsBackend.Tests;

/// <summary>
/// Password reset by emailed link (1 Jan 2027, #24): email only, same outcome whether or not the email has accounts,
/// tick any of the accounts, one use, 10 minutes, a newer link cancels the older one, at most 3 links an hour,
/// sign-out everywhere, "This wasn't me" locks until a new reset, staff authenticator code when it is switched on.
/// </summary>
public class PasswordResetTests
{
    private const string Email = "reset.test@shms.test";
    private const string OldPassword = "OldPassword1!";
    private const string NewPassword = "Brand-New-Pass9";
    private static readonly DateTime T0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Rig
    {
        public ShmsDbContext Db = null!;
        public PasswordResetService Svc = null!;
        public Mock<IEmailService> Mail = new();
        public Mock<INotificationService> Notes = new();
        public Mock<IAuthenticatorService> Totp = new();
        public List<string> Links = new();
        public string? NotMeUrl;
        public DateTime Now = T0;
    }

    private static Rig Build(bool skipStaffCodes = false)
    {
        var r = new Rig
        {
            Db = new ShmsDbContext(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
        };
        r.Mail.Setup(m => m.SendPasswordResetLinkEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((_, _, link) => r.Links.Add(link)).ReturnsAsync(true);
        r.Mail.Setup(m => m.SendPasswordChangedEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PasswordChangedEmail>()))
            .Callback<string, string, PasswordChangedEmail>((_, _, d) => r.NotMeUrl = d.NotMeUrl).ReturnsAsync(true);
        var urls = new Mock<FrontendUrls>();
        urls.Setup(u => u.GetPortalBaseUrl()).Returns("https://portal.test");
        urls.Setup(u => u.GetBaseUrl()).Returns("https://staff.test");
        var protector = new Mock<ISecretProtector>();
        protector.Setup(p => p.Unprotect(It.IsAny<string?>())).Returns<string?>(s => s);
        var store = new SessionStore(r.Db, new MemoryCache(new MemoryCacheOptions()), Mock.Of<ISecurityEventService>());
        r.Svc = new PasswordResetService(r.Db, r.Mail.Object, r.Notes.Object, urls.Object, store, Mock.Of<ISecurityEventService>(),
            r.Totp.Object, protector.Object, Mock.Of<IServiceScopeFactory>(), new ConfigurationBuilder().Build(),
            NullLogger<PasswordResetService>.Instance)
        {
            Clock = () => r.Now,
            SkipStaffCodes = () => skipStaffCodes
        };
        return r;
    }

    private static T Client<T>(string password = OldPassword) where T : PortalUser, new() => new()
    {
        Id = Guid.NewGuid(), Email = Email, FirstName = "Ronald", LastName = "Test",
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, 4), IsActive = true, IsEmailVerified = true,
        CreatedAt = T0, UpdatedAt = T0
    };

    private static T Staff<T>(bool authenticator) where T : Admin, new() => new()
    {
        Id = Guid.NewGuid(), Email = Email, FirstName = "Ronald", LastName = "Test",
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(OldPassword, 4), IsActive = true, IsEmailVerified = true,
        TotpEnabledAt = authenticator ? T0 : null, TotpSecretEnc = authenticator ? "SECRET" : null,
        CreatedAt = T0, UpdatedAt = T0
    };

    private static string TokenOf(string link) => link[(link.IndexOf("#t=", StringComparison.Ordinal) + 3)..];

    private static async Task<string> RequestLink(Rig r, string scope = ResetScopes.Client)
    {
        await r.Svc.ProcessRequestAsync(Email.ToUpperInvariant(), scope, "1.2.3.4", "Mozilla/5.0 (Windows NT 10.0) Chrome/120");
        return TokenOf(r.Links.Last());
    }

    private static async Task<(Landlord l, Explorer e, Tenant t)> ThreeClients(Rig r)
    {
        var l = Client<Landlord>(); var e = Client<Explorer>(); var t = Client<Tenant>();
        r.Db.PortalUsers.AddRange(l, e, t);
        await r.Db.SaveChangesAsync();
        return (l, e, t);
    }

    private static CompleteResetDto Complete(string token, params string[] roles) =>
        new() { Token = token, Roles = roles.ToList(), NewPassword = NewPassword };

    // ---- request ----

    [Fact]
    public async Task Unknown_email_sends_nothing()
    {
        var r = Build();
        await r.Svc.ProcessRequestAsync("nobody@shms.test", ResetScopes.Client, null, null);
        Assert.Empty(r.Links);
        Assert.Empty(r.Db.PasswordResetLinks);
    }

    [Fact]
    public async Task Link_points_to_the_portal_with_the_code_after_the_hash_and_only_its_fingerprint_is_stored()
    {
        var r = Build();
        await ThreeClients(r);
        var token = await RequestLink(r);

        Assert.StartsWith("https://portal.test/public/reset-password#t=", r.Links.Single());
        var row = await r.Db.PasswordResetLinks.SingleAsync();
        Assert.NotEqual(token, row.TokenHash);
        Assert.Equal(PasswordResetService.Hash(token), row.TokenHash);
        Assert.Equal(T0.AddMinutes(10), row.ExpiresAt);
        Assert.Equal(Email, row.Email);
    }

    [Fact]
    public async Task A_newer_link_cancels_the_older_one()
    {
        var r = Build();
        await ThreeClients(r);
        var first = await RequestLink(r);
        var second = await RequestLink(r);

        Assert.False((await r.Svc.OpenAsync(first, true)).Success);
        Assert.True((await r.Svc.OpenAsync(second, true)).Success);
    }

    [Fact]
    public async Task At_most_three_links_an_hour()
    {
        var r = Build();
        await ThreeClients(r);
        for (var i = 0; i < 5; i++) await r.Svc.ProcessRequestAsync(Email, ResetScopes.Client, null, null);
        Assert.Equal(3, r.Links.Count);

        r.Now = T0.AddMinutes(61);
        await r.Svc.ProcessRequestAsync(Email, ResetScopes.Client, null, null);
        Assert.Equal(4, r.Links.Count);
    }

    // ---- open ----

    [Fact]
    public async Task Opening_lists_every_account_of_the_email()
    {
        var r = Build();
        await ThreeClients(r);
        var info = await r.Svc.OpenAsync(await RequestLink(r), true);

        Assert.True(info.Success);
        Assert.Equal(Email, info.Data!.Email);
        Assert.Equal(3, info.Data.Accounts.Count);
        Assert.Contains(info.Data.Accounts, a => a.Role == "Landlord");
        Assert.Contains(info.Data.Accounts, a => a.Role == "Explorer");
        Assert.Contains(info.Data.Accounts, a => a.Role == "Tenant");
    }

    [Fact]
    public async Task Opening_does_not_use_up_the_link()
    {
        var r = Build();
        await ThreeClients(r);
        var token = await RequestLink(r);
        await r.Svc.OpenAsync(token, true);
        await r.Svc.OpenAsync(token, true);
        Assert.True((await r.Svc.CompleteAsync(Complete(token, "Landlord"), true, null, null)).Success);
    }

    [Fact]
    public async Task Link_expires_after_ten_minutes()
    {
        var r = Build();
        await ThreeClients(r);
        var token = await RequestLink(r);
        r.Now = T0.AddMinutes(10).AddSeconds(1);

        var open = await r.Svc.OpenAsync(token, true);
        Assert.False(open.Success);
        Assert.Equal(PasswordResetService.ExpiredMessage, open.Message);
        Assert.False((await r.Svc.CompleteAsync(Complete(token, "Landlord"), true, null, null)).Success);
    }

    [Fact]
    public async Task A_made_up_code_is_refused()
    {
        var r = Build();
        await ThreeClients(r);
        await RequestLink(r);
        Assert.False((await r.Svc.OpenAsync(PasswordResetService.NewToken(), true)).Success);
        Assert.False((await r.Svc.OpenAsync("short", true)).Success);
    }

    // ---- complete ----

    [Fact]
    public async Task Only_the_ticked_accounts_change_and_the_link_works_once()
    {
        var r = Build();
        var (l, e, t) = await ThreeClients(r);
        var token = await RequestLink(r);

        var done = await r.Svc.CompleteAsync(Complete(token, "Landlord", "Tenant"), true, "1.2.3.4", "Mozilla/5.0 Chrome/120");
        Assert.True(done.Success);

        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, l.PasswordHash));
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, t.PasswordHash));
        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, e.PasswordHash));

        var again = await r.Svc.CompleteAsync(Complete(token, "Explorer"), true, null, null);
        Assert.False(again.Success);
        Assert.Equal(PasswordResetService.ExpiredMessage, again.Message);
        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, e.PasswordHash));
    }

    [Fact]
    public async Task All_accounts_can_be_ticked()
    {
        var r = Build();
        var (l, e, t) = await ThreeClients(r);
        var done = await r.Svc.CompleteAsync(Complete(await RequestLink(r), "Landlord", "Explorer", "Tenant"), true, null, null);
        Assert.True(done.Success);
        Assert.All(new PortalUser[] { l, e, t }, u => Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, u.PasswordHash)));
    }

    [Fact]
    public async Task No_account_ticked_or_an_account_the_email_does_not_have_is_refused()
    {
        var r = Build();
        await ThreeClients(r);
        var token = await RequestLink(r);
        Assert.False((await r.Svc.CompleteAsync(Complete(token), true, null, null)).Success);
        Assert.False((await r.Svc.CompleteAsync(Complete(token, "Landlord", "Agent"), true, null, null)).Success);
        Assert.True((await r.Svc.OpenAsync(token, true)).Success);   // still usable
    }

    [Theory]
    [InlineData("short1!")]
    [InlineData("password123")]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData(OldPassword)]
    public async Task Weak_or_current_password_is_refused(string pw)
    {
        var r = Build();
        var (l, _, _) = await ThreeClients(r);
        var dto = Complete(await RequestLink(r), "Landlord");
        dto.NewPassword = pw;
        Assert.False((await r.Svc.CompleteAsync(dto, true, null, null)).Success);
        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, l.PasswordHash));
    }

    [Fact]
    public async Task Reset_unlocks_signs_out_every_device_and_sends_the_notices()
    {
        var r = Build();
        var (l, _, _) = await ThreeClients(r);
        l.IsLockedOut = true; l.FailedLoginAttempts = 4;
        r.Db.UserSessions.Add(new UserSession { Id = Guid.NewGuid(), UserId = l.Id, UserKind = SessionKinds.Portal, TokenHash = "A", CreatedAt = T0, ExpiresAt = T0.AddHours(2) });
        r.Db.UserSessions.Add(new UserSession { Id = Guid.NewGuid(), UserId = l.Id, UserKind = SessionKinds.Portal, TokenHash = "B", CreatedAt = T0, ExpiresAt = T0.AddHours(2) });
        await r.Db.SaveChangesAsync();

        Assert.True((await r.Svc.CompleteAsync(Complete(await RequestLink(r), "Landlord"), true, null, null)).Success);

        Assert.False(l.IsLockedOut);
        Assert.Equal(0, l.FailedLoginAttempts);
        Assert.All(r.Db.UserSessions.Where(s => s.UserId == l.Id), s => Assert.NotNull(s.RevokedAt));
        r.Mail.Verify(m => m.SendPasswordChangedEmailAsync(Email, It.IsAny<string>(),
            It.Is<PasswordChangedEmail>(d => d.Accounts.SequenceEqual(new[] { "Landlord" }))), Times.Once);
        r.Notes.Verify(n => n.SendForcedToUserAsync(l.Id.ToString(), It.IsAny<string>(), "security", null, null), Times.Once);
        Assert.StartsWith("https://portal.test/public/not-me#t=", r.NotMeUrl);
    }

    // ---- "This wasn't me" ----

    [Fact]
    public async Task Not_me_locks_the_reset_accounts_only_and_a_new_reset_opens_them()
    {
        var r = Build();
        var (l, e, _) = await ThreeClients(r);
        Assert.True((await r.Svc.CompleteAsync(Complete(await RequestLink(r), "Landlord"), true, null, null)).Success);
        var notMe = TokenOf(r.NotMeUrl!);

        var info = await r.Svc.OpenNotMeAsync(notMe);
        Assert.Equal(new[] { "Landlord" }, info.Data!.Accounts);

        Assert.True((await r.Svc.ConfirmNotMeAsync(notMe, null)).Success);
        Assert.True(l.IsLockedOut);
        Assert.False(e.IsLockedOut);
        Assert.False((await r.Svc.ConfirmNotMeAsync(notMe, null)).Success);   // works once
        r.Mail.Verify(m => m.SendAccountsLockedByOwnerEmailAsync(Email, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "Landlord" })), "https://portal.test/public/forgot-password"), Times.Once);

        r.Now = T0.AddMinutes(2);
        var dto = Complete(await RequestLink(r), "Landlord");
        dto.NewPassword = "Another-Pass-77";
        Assert.True((await r.Svc.CompleteAsync(dto, true, null, null)).Success);
        Assert.False(l.IsLockedOut);
    }

    [Fact]
    public async Task Not_me_cancels_a_reset_link_still_waiting()
    {
        var r = Build();
        await ThreeClients(r);
        Assert.True((await r.Svc.CompleteAsync(Complete(await RequestLink(r), "Landlord"), true, null, null)).Success);
        var notMe = TokenOf(r.NotMeUrl!);
        var waiting = await RequestLink(r);

        Assert.True((await r.Svc.ConfirmNotMeAsync(notMe, null)).Success);
        Assert.False((await r.Svc.OpenAsync(waiting, true)).Success);
    }

    // ---- staff ----

    [Fact]
    public async Task Public_staff_page_never_lists_super_admin_or_admin()
    {
        var r = Build();
        r.Db.Admins.AddRange(Staff<Manager>(false), Staff<SuperAdmin>(false), Staff<AdminUser>(false));
        await r.Db.SaveChangesAsync();

        var info = await r.Svc.OpenAsync(await RequestLink(r, ResetScopes.Staff), true);
        Assert.Equal(new[] { "Manager" }, info.Data!.Accounts.Select(a => a.Role).ToArray());
        Assert.StartsWith("https://staff.test/reset-password#t=", r.Links.Last());
    }

    [Fact]
    public async Task Separate_staff_page_link_lists_super_admin_and_admin_and_needs_an_approved_address()
    {
        var r = Build();
        r.Db.Admins.AddRange(Staff<Manager>(false), Staff<SuperAdmin>(false));
        await r.Db.SaveChangesAsync();

        var token = await RequestLink(r, ResetScopes.StaffPrivileged);
        Assert.StartsWith("https://staff.test/staff-portal/reset-password#t=", r.Links.Last());
        Assert.False((await r.Svc.OpenAsync(token, privilegedIpAllowed: false)).Success);
        var info = await r.Svc.OpenAsync(token, privilegedIpAllowed: true);
        Assert.Equal(new[] { "SuperAdmin" }, info.Data!.Accounts.Select(a => a.Role).ToArray());
        Assert.Equal("Super Admin", info.Data.Accounts[0].Label);
    }

    [Fact]
    public async Task Staff_with_an_authenticator_need_its_code()
    {
        var r = Build();
        var m = Staff<Manager>(true);
        r.Db.Admins.Add(m);
        await r.Db.SaveChangesAsync();
        r.Totp.Setup(t => t.VerifyCode("SECRET", "123456", It.IsAny<long>())).Returns(99L);

        var token = await RequestLink(r, ResetScopes.Staff);
        Assert.True((await r.Svc.OpenAsync(token, true)).Data!.Accounts.Single().NeedsCode);

        var wrong = Complete(token, "Manager");
        wrong.Codes = new() { ["Manager"] = "000000" };
        Assert.False((await r.Svc.CompleteAsync(wrong, true, null, null)).Success);
        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, m.PasswordHash));

        var right = Complete(token, "Manager");
        right.Codes = new() { ["Manager"] = "123456" };
        Assert.True((await r.Svc.CompleteAsync(right, true, null, null)).Success);
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, m.PasswordHash));
        Assert.Equal(99L, m.TotpLastStep);
    }

    [Fact]
    public async Task Five_wrong_codes_end_the_link()
    {
        var r = Build();
        r.Db.Admins.Add(Staff<Manager>(true));
        await r.Db.SaveChangesAsync();
        var token = await RequestLink(r, ResetScopes.Staff);
        for (var i = 0; i < 5; i++)
        {
            var dto = Complete(token, "Manager");
            dto.Codes = new() { ["Manager"] = "000000" };
            await r.Svc.CompleteAsync(dto, true, null, null);
        }
        Assert.False((await r.Svc.OpenAsync(token, true)).Success);
    }

    [Fact]
    public async Task While_the_temporary_switch_is_on_staff_codes_are_not_asked()
    {
        var r = Build(skipStaffCodes: true);
        var m = Staff<Manager>(true);
        r.Db.Admins.Add(m);
        await r.Db.SaveChangesAsync();
        var token = await RequestLink(r, ResetScopes.Staff);

        Assert.False((await r.Svc.OpenAsync(token, true)).Data!.Accounts.Single().NeedsCode);
        Assert.True((await r.Svc.CompleteAsync(Complete(token, "Manager"), true, null, null)).Success);
    }

    [Fact]
    public async Task Client_link_never_reaches_staff_accounts()
    {
        var r = Build();
        var m = Staff<Manager>(false);
        r.Db.Admins.Add(m);
        r.Db.PortalUsers.Add(Client<Landlord>());
        await r.Db.SaveChangesAsync();

        var token = await RequestLink(r);
        Assert.Equal(new[] { "Landlord" }, (await r.Svc.OpenAsync(token, true)).Data!.Accounts.Select(a => a.Role).ToArray());
        Assert.False((await r.Svc.CompleteAsync(Complete(token, "Manager"), true, null, null)).Success);
        Assert.True(BCrypt.Net.BCrypt.Verify(OldPassword, m.PasswordHash));
    }
}
