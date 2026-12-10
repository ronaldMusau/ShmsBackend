using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ShmsBackend.Api.Common;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Models.DTOs.PortalAuth;
using ShmsBackend.Api.Services.Agreements;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.PortalAuth;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Repositories;
using Xunit;
using FrontendUrls = ShmsBackend.Api.Services.Common.IFrontendUrlService;

namespace ShmsBackend.Tests;

/// <summary>
/// Refresh tokens must never sit in the database as the token itself. The person keeps the real token; the database keeps only its
/// hash, so a copy of the database cannot be used to keep a session alive. These tests go through the public sign-in and refresh
/// methods only, with an in-memory database, so no real account is touched.
/// </summary>
public class RefreshTokenHashingTests
{
    private static ShmsDbContext NewContext() => new(new DbContextOptionsBuilder<ShmsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static IOptions<JwtOptions> Jwt() => Options.Create(new JwtOptions { RefreshTokenExpirationDays = 7 });

    private static Mock<ITokenService> Tokens(params string[] refreshTokensInOrder)
    {
        var queue = new Queue<string>(refreshTokensInOrder);
        var m = new Mock<ITokenService>();
        m.Setup(t => t.GenerateRefreshToken()).Returns(() => queue.Dequeue());
        m.Setup(t => t.GenerateAccessToken(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ShmsBackend.Data.Enums.UserType>())).Returns("access");
        m.Setup(t => t.GeneratePortalAccessToken(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ShmsBackend.Data.Enums.PortalUserType>())).Returns("access");
        return m;
    }

    private static AuthService NewAuthService(ShmsDbContext db, Mock<ITokenService> tokens, Mock<ILoginOtpService>? otp = null)
        => new(new UnitOfWork(db), tokens.Object, Mock.Of<IEmailService>(), Mock.Of<ITokenBlacklistService>(),
            NullLogger<AuthService>.Instance, Mock.Of<FrontendUrls>(), Mock.Of<IWeeklyPasswordService>(), Jwt(),
            Mock.Of<ISecurityEventService>(), (otp ?? new Mock<ILoginOtpService>()).Object);

    private static PortalAuthService NewPortalService(ShmsDbContext db, Mock<ITokenService> tokens)
        => new(new UnitOfWork(db), tokens.Object, Mock.Of<IEmailService>(), Mock.Of<INotificationService>(), Mock.Of<ITokenBlacklistService>(),
            Mock.Of<FrontendUrls>(), Mock.Of<IWeeklyClientPasswordService>(), Mock.Of<IAgreementService>(),
            NullLogger<PortalAuthService>.Instance, Jwt(), db);

    private static SuperAdmin SeedAdmin(ShmsDbContext db, string? storedRefresh = null)
    {
        var a = new SuperAdmin
        {
            Id = Guid.NewGuid(), Email = "boss@staff.test", FirstName = "Boss", LastName = "Admin", PasswordHash = "x",
            IsActive = true, IsEmailVerified = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            RefreshToken = storedRefresh, RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(1)
        };
        db.SuperAdmins.Add(a);
        db.SaveChanges();
        return a;
    }

    private static Landlord SeedLandlord(ShmsDbContext db, string? storedRefresh = null)
    {
        var l = new Landlord
        {
            Id = Guid.NewGuid(), Email = "owner@portal.test", FirstName = "Owner", LastName = "Landlord", PasswordHash = "x",
            IsActive = true, IsEmailVerified = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            RefreshToken = storedRefresh, RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(1)
        };
        db.Landlords.Add(l);
        db.SaveChanges();
        return l;
    }

    [Fact]
    public void Hash_is_stable_and_is_not_the_token()
    {
        Assert.Equal(RefreshTokenHash.Of("abc"), RefreshTokenHash.Of("abc"));
        Assert.NotEqual("abc", RefreshTokenHash.Of("abc"));
        Assert.NotEqual(RefreshTokenHash.Of("abc"), RefreshTokenHash.Of("abd"));
    }

    // ---- staff ----

    [Fact]
    public async Task Staff_sign_in_gives_the_real_token_and_stores_only_its_hash()
    {
        using var db = NewContext();
        var admin = SeedAdmin(db);
        var otp = new Mock<ILoginOtpService>();
        otp.Setup(o => o.VerifyAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new OtpVerify(OtpResult.Ok, admin, 0, Kind: 1));
        var svc = NewAuthService(db, Tokens("raw-1"), otp);

        var result = await svc.VerifyLoginOtpAsync(new VerifyLoginOtpDto { ChallengeId = Guid.NewGuid(), Code = "123456" }, "127.0.0.1");

        Assert.True(result.Success);
        Assert.Equal("raw-1", result.Data!.RefreshToken);
        var stored = (await db.SuperAdmins.AsNoTracking().SingleAsync()).RefreshToken;
        Assert.Equal(RefreshTokenHash.Of("raw-1"), stored);
        Assert.NotEqual("raw-1", stored);
    }

    [Fact]
    public async Task Staff_refresh_works_once_then_the_old_token_is_refused()
    {
        using var db = NewContext();
        SeedAdmin(db, RefreshTokenHash.Of("raw-1"));
        var svc = NewAuthService(db, Tokens("raw-2"));

        var first = await svc.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = "raw-1" });
        var again = await svc.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = "raw-1" });

        Assert.True(first.Success);
        Assert.Equal("raw-2", first.Data!.RefreshToken);
        Assert.Equal(RefreshTokenHash.Of("raw-2"), (await db.SuperAdmins.AsNoTracking().SingleAsync()).RefreshToken);
        Assert.False(again.Success);
    }

    [Fact]
    public async Task Staff_refresh_refuses_the_stored_hash_when_it_is_presented_as_a_token()
    {
        using var db = NewContext();
        var hash = RefreshTokenHash.Of("raw-1");
        SeedAdmin(db, hash);
        var svc = NewAuthService(db, Tokens("raw-2"));

        var result = await svc.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = hash });

        Assert.False(result.Success);
    }

    // ---- clients (tenant, landlord, agent, explorer) ----

    [Fact]
    public async Task Client_refresh_works_once_then_the_old_token_is_refused()
    {
        using var db = NewContext();
        SeedLandlord(db, RefreshTokenHash.Of("raw-1"));
        var svc = NewPortalService(db, Tokens("raw-2"));

        var first = await svc.RefreshTokenAsync(new PortalRefreshTokenDto { RefreshToken = "raw-1" });
        var again = await svc.RefreshTokenAsync(new PortalRefreshTokenDto { RefreshToken = "raw-1" });

        Assert.True(first.Success);
        Assert.Equal("raw-2", first.Data!.RefreshToken);
        Assert.Equal(RefreshTokenHash.Of("raw-2"), (await db.Landlords.AsNoTracking().SingleAsync()).RefreshToken);
        Assert.False(again.Success);
    }

    [Fact]
    public async Task Client_refresh_refuses_the_stored_hash_when_it_is_presented_as_a_token()
    {
        using var db = NewContext();
        var hash = RefreshTokenHash.Of("raw-1");
        SeedLandlord(db, hash);
        var svc = NewPortalService(db, Tokens("raw-2"));

        var result = await svc.RefreshTokenAsync(new PortalRefreshTokenDto { RefreshToken = hash });

        Assert.False(result.Success);
    }

    [Fact]
    public async Task Client_refresh_refuses_an_old_unhashed_token_left_over_from_before_the_change()
    {
        using var db = NewContext();
        SeedLandlord(db, "legacy-plain-token");
        var svc = NewPortalService(db, Tokens("raw-2"));

        var result = await svc.RefreshTokenAsync(new PortalRefreshTokenDto { RefreshToken = "legacy-plain-token" });

        Assert.False(result.Success);   // the person signs in again once; the plain value is never trusted
    }
}
