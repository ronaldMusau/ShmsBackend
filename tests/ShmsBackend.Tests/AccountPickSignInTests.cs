using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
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
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Repositories;
using Xunit;
using FrontendUrls = ShmsBackend.Api.Services.Common.IFrontendUrlService;

namespace ShmsBackend.Tests;

/// <summary>
/// Phone app sign-in with no role (14 Dec 2026): the password decides which of the email's accounts opens.
/// One = signed in; several = "Which account?"; none = one failed try on each account and a reply that never says
/// which accounts exist. Locked, deactivated and unverified are only told after the password is right.
/// </summary>
public class AccountPickSignInTests
{
    private const string Email = "two.roles@portal.test";

    private static ShmsDbContext NewContext() => new(new DbContextOptionsBuilder<ShmsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static T Account<T>(PortalUserType type, string password, string email = Email) where T : PortalUser, new() => new()
    {
        Id = Guid.NewGuid(), Email = email, FirstName = "Ronald", LastName = "Test", PortalUserType = type,
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, 4),
        IsActive = true, IsEmailVerified = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
    };

    private static (PortalAuthService svc, Mock<IEmailService> email) Service(ShmsDbContext db)
    {
        var tokens = new Mock<ITokenService>();
        tokens.Setup(t => t.GeneratePortalAccessToken(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<PortalUserType>(), It.IsAny<Guid?>())).Returns("access");
        var email = new Mock<IEmailService>();
        var store = new SessionStore(db, new MemoryCache(new MemoryCacheOptions()), Mock.Of<ISecurityEventService>());
        var svc = new PortalAuthService(new UnitOfWork(db), tokens.Object, email.Object, Mock.Of<INotificationService>(),
            Mock.Of<ITokenBlacklistService>(), Mock.Of<FrontendUrls>(), Mock.Of<IWeeklyClientPasswordService>(), Mock.Of<IAgreementService>(),
            NullLogger<PortalAuthService>.Instance, Options.Create(new JwtOptions()), db, store, Mock.Of<INewDeviceAlert>());
        return (svc, email);
    }

    private static PortalLoginDto NoRole(string password, string email = Email) => new() { Email = email, Password = password };

    [Fact]
    public async Task One_account_signs_straight_in_without_a_role()
    {
        using var db = NewContext();
        var landlord = Account<Landlord>(PortalUserType.Landlord, "Password123!");
        db.Landlords.Add(landlord); db.SaveChanges();

        var r = await Service(db).svc.LoginAsync(NoRole("Password123!"));

        Assert.True(r.Success, r.Message);
        Assert.Equal("Landlord", r.Data!.Role);
        Assert.False(string.IsNullOrEmpty(r.Data.RefreshToken));
        Assert.Null(r.Data.AccountChoices);
        Assert.Equal(landlord.Id, (await db.UserSessions.SingleAsync()).UserId);
    }

    [Fact]
    public async Task Same_password_on_two_accounts_asks_which_and_signs_nobody_in()
    {
        using var db = NewContext();
        db.Landlords.Add(Account<Landlord>(PortalUserType.Landlord, "Password123!"));
        db.Explorers.Add(Account<Explorer>(PortalUserType.Explorer, "Password123!"));
        db.SaveChanges();

        var r = await Service(db).svc.LoginAsync(NoRole("Password123!"));

        Assert.True(r.Success, r.Message);
        Assert.Equal(new[] { "Landlord", "Explorer" }.OrderBy(x => x), r.Data!.AccountChoices!.Select(c => c.Role).OrderBy(x => x));
        Assert.True(string.IsNullOrEmpty(r.Data.AccessToken));
        Assert.True(string.IsNullOrEmpty(r.Data.RefreshToken));
        Assert.Empty(db.UserSessions);
    }

    [Fact]
    public async Task Picking_from_the_choices_signs_in_that_account()
    {
        using var db = NewContext();
        db.Landlords.Add(Account<Landlord>(PortalUserType.Landlord, "Password123!"));
        var explorer = Account<Explorer>(PortalUserType.Explorer, "Password123!");
        db.Explorers.Add(explorer); db.SaveChanges();

        var r = await Service(db).svc.LoginAsync(new PortalLoginDto { Email = Email, Password = "Password123!", PortalUserType = PortalUserType.Explorer });

        Assert.True(r.Success, r.Message);
        Assert.Equal("Explorer", r.Data!.Role);
        Assert.Equal(explorer.Id, (await db.UserSessions.SingleAsync()).UserId);
    }

    [Fact]
    public async Task Different_passwords_open_only_the_matching_account_and_never_list_the_other()
    {
        using var db = NewContext();
        db.Landlords.Add(Account<Landlord>(PortalUserType.Landlord, "LandlordPass1!"));
        db.Explorers.Add(Account<Explorer>(PortalUserType.Explorer, "ExplorerPass1!"));
        db.SaveChanges();

        var r = await Service(db).svc.LoginAsync(NoRole("ExplorerPass1!"));

        Assert.True(r.Success, r.Message);
        Assert.Equal("Explorer", r.Data!.Role);
        Assert.Null(r.Data.AccountChoices);
    }

    [Fact]
    public async Task Wrong_password_costs_a_try_on_every_account_and_says_nothing_about_them()
    {
        using var db = NewContext();
        db.Landlords.Add(Account<Landlord>(PortalUserType.Landlord, "Password123!"));
        db.Explorers.Add(Account<Explorer>(PortalUserType.Explorer, "Password123!"));
        db.SaveChanges();

        var r = await Service(db).svc.LoginAsync(NoRole("WrongPass99!"));

        Assert.False(r.Success);
        Assert.Equal("Invalid email or password.", r.Message);
        Assert.All(await db.PortalUsers.AsNoTracking().ToListAsync(), u => Assert.Equal(1, u.FailedLoginAttempts));
        Assert.Empty(db.UserSessions);
    }

    [Fact]
    public async Task Four_wrong_tries_lock_every_account_and_send_one_email()
    {
        using var db = NewContext();
        db.Landlords.Add(Account<Landlord>(PortalUserType.Landlord, "Password123!"));
        db.Explorers.Add(Account<Explorer>(PortalUserType.Explorer, "Password123!"));
        db.SaveChanges();
        var (svc, email) = Service(db);

        for (var i = 0; i < 4; i++) await svc.LoginAsync(NoRole("WrongPass99!"));

        Assert.All(await db.PortalUsers.AsNoTracking().ToListAsync(), u => Assert.True(u.IsLockedOut));
        email.Verify(e => e.SendAccountLockedEmailAsync(Email, It.IsAny<string>()), Times.Once);
        // Even the right password now meets the lock, and only because the password was right is that said.
        var right = await svc.LoginAsync(NoRole("Password123!"));
        Assert.False(right.Success);
        Assert.Contains("locked", right.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unknown_email_gets_the_same_reply_as_a_wrong_password()
    {
        using var db = NewContext();
        var r = await Service(db).svc.LoginAsync(NoRole("Password123!", "nobody@portal.test"));
        Assert.False(r.Success);
        Assert.Equal("Invalid email or password.", r.Message);
    }

    [Fact]
    public async Task Deactivated_is_only_told_after_the_right_password()
    {
        using var db = NewContext();
        var landlord = Account<Landlord>(PortalUserType.Landlord, "Password123!");
        landlord.IsActive = false;
        db.Landlords.Add(landlord); db.SaveChanges();
        var (svc, _) = Service(db);

        var wrong = await svc.LoginAsync(NoRole("WrongPass99!"));
        var right = await svc.LoginAsync(NoRole("Password123!"));

        Assert.Equal("Invalid email or password.", wrong.Message);
        Assert.Contains("deactivated", right.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.UserSessions);
    }

    [Fact]
    public async Task An_account_that_cannot_sign_in_is_left_out_of_the_choices()
    {
        using var db = NewContext();
        var landlord = Account<Landlord>(PortalUserType.Landlord, "Password123!");
        landlord.IsActive = false;
        var explorer = Account<Explorer>(PortalUserType.Explorer, "Password123!");
        db.Landlords.Add(landlord); db.Explorers.Add(explorer); db.SaveChanges();

        var r = await Service(db).svc.LoginAsync(NoRole("Password123!"));

        Assert.True(r.Success, r.Message);
        Assert.Equal("Explorer", r.Data!.Role);
        Assert.Null(r.Data.AccountChoices);
    }

    [Fact]
    public async Task A_right_password_clears_earlier_failed_tries_on_every_account_it_opens()
    {
        using var db = NewContext();
        db.Landlords.Add(Account<Landlord>(PortalUserType.Landlord, "Password123!"));
        db.Explorers.Add(Account<Explorer>(PortalUserType.Explorer, "Password123!"));
        db.SaveChanges();
        var (svc, _) = Service(db);

        await svc.LoginAsync(NoRole("WrongPass99!"));
        await svc.LoginAsync(NoRole("Password123!"));

        Assert.All(await db.PortalUsers.AsNoTracking().ToListAsync(), u => Assert.Equal(0, u.FailedLoginAttempts));
    }
}
