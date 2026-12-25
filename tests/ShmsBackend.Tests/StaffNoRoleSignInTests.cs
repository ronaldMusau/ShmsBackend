using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Repositories;
using Xunit;
using FrontendUrls = ShmsBackend.Api.Services.Common.IFrontendUrlService;

namespace ShmsBackend.Tests;

/// <summary>
/// Staff sign-in with no role (25 Dec 2026), same rules as the client portal: the password decides which of the email's
/// staff accounts opens, but only among the roles the page allows (staff page SuperAdmin/Admin, public page the rest).
/// </summary>
public class StaffNoRoleSignInTests
{
    private const string Email = "staff.roles@shms.test";

    private static ShmsDbContext NewContext() => new(new DbContextOptionsBuilder<ShmsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static T Account<T>(string password) where T : Admin, new() => new()
    {
        Id = Guid.NewGuid(), Email = Email, FirstName = "Ronald", LastName = "Test",
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, 4),
        IsActive = true, IsEmailVerified = true, TotpEnabledAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
    };

    private static AuthService Service(ShmsDbContext db)
    {
        var otp = new Mock<ILoginOtpService>();
        otp.Setup(o => o.IssueAuthenticatorAsync(It.IsAny<Admin>(), It.IsAny<string?>())).ReturnsAsync(Guid.NewGuid());
        var store = new SessionStore(db, new MemoryCache(new MemoryCacheOptions()), Mock.Of<ISecurityEventService>());
        return new AuthService(new UnitOfWork(db), Mock.Of<ITokenService>(), Mock.Of<IEmailService>(), Mock.Of<ITokenBlacklistService>(),
            NullLogger<AuthService>.Instance, Mock.Of<FrontendUrls>(), Mock.Of<IWeeklyPasswordService>(), Options.Create(new JwtOptions()),
            Mock.Of<ISecurityEventService>(), otp.Object, store, Mock.Of<INewDeviceAlert>());
    }

    private static LoginDto NoRole(string password, bool staffPage = false) => new() { Email = Email, Password = password, StaffPortal = staffPage };

    [Fact]
    public async Task One_account_goes_straight_to_the_code_step()
    {
        using var db = NewContext();
        db.Admins.Add(Account<Manager>("Password123!"));
        await db.SaveChangesAsync();

        var r = await Service(db).LoginAsync(NoRole("Password123!"));

        Assert.True(r.Success);
        Assert.True(r.Data!.RequiresOtp);
        Assert.Null(r.Data.AccountChoices);
    }

    [Fact]
    public async Task Several_accounts_with_that_password_are_listed()
    {
        using var db = NewContext();
        db.Admins.Add(Account<Manager>("Password123!"));
        db.Admins.Add(Account<Accountant>("Password123!"));
        db.Admins.Add(Account<Secretary>("Other123!"));
        await db.SaveChangesAsync();

        var r = await Service(db).LoginAsync(NoRole("Password123!"));

        Assert.True(r.Success);
        Assert.False(r.Data!.RequiresOtp);
        Assert.Equal(new[] { UserType.Manager, UserType.Accountant }, r.Data.AccountChoices!.Select(c => c.UserType).ToArray());
    }

    [Fact]
    public async Task The_public_page_never_opens_a_SuperAdmin_or_Admin_account()
    {
        using var db = NewContext();
        db.Admins.Add(Account<SuperAdmin>("Password123!"));
        await db.SaveChangesAsync();

        var r = await Service(db).LoginAsync(NoRole("Password123!", staffPage: false));

        Assert.False(r.Success);
        Assert.Equal("Invalid email or password.", r.Message);
    }

    [Fact]
    public async Task The_staff_page_only_looks_at_SuperAdmin_and_Admin()
    {
        using var db = NewContext();
        db.Admins.Add(Account<SuperAdmin>("Password123!"));
        db.Admins.Add(Account<Manager>("Password123!"));
        await db.SaveChangesAsync();

        var r = await Service(db).LoginAsync(NoRole("Password123!", staffPage: true));

        Assert.True(r.Success);
        Assert.True(r.Data!.RequiresOtp);   // only the SuperAdmin counted, so no choice
    }

    [Fact]
    public async Task A_wrong_password_costs_one_try_on_each_account_on_that_page()
    {
        using var db = NewContext();
        var manager = Account<Manager>("Password123!");
        var accountant = Account<Accountant>("Password123!");
        var superAdmin = Account<SuperAdmin>("Password123!");
        db.Admins.AddRange(manager, accountant, superAdmin);
        await db.SaveChangesAsync();

        var r = await Service(db).LoginAsync(NoRole("Wrong1234!"));

        Assert.False(r.Success);
        Assert.Equal("Invalid email or password.", r.Message);
        Assert.Equal(1, manager.FailedLoginAttempts);
        Assert.Equal(1, accountant.FailedLoginAttempts);
        Assert.Equal(0, superAdmin.FailedLoginAttempts);   // not on the public page
    }
}
