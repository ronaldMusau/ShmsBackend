using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Hubs;
using ShmsBackend.Api.Middleware;
using ShmsBackend.Api.Services.Agreements;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services;
using ShmsBackend.Api.Services.User;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Portal;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.PortalAuth;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Api.Services.Reports;
using ShmsBackend.Api.Services.Reward;
using ShmsBackend.Api.Utilities;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Repositories;
using ShmsBackend.Data.Repositories.Interfaces;
using System.Text;
using System.Security.Claims;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Daily log files (logs\api-yyyy-MM-dd.log, Nairobi dates) beside the console, so a whole day can be searched.
// Information and up on a developer machine, Warning and up elsewhere; change with the optional "FileLogging" section.
{
    var fileLogging = builder.Configuration.GetSection("FileLogging").Get<ShmsBackend.Api.Logging.FileLoggingOptions>()
        ?? new ShmsBackend.Api.Logging.FileLoggingOptions();
    if (fileLogging.Enabled)
        builder.Logging.AddProvider(new ShmsBackend.Api.Logging.FileLoggerProvider(
            fileLogging, builder.Environment.ContentRootPath, builder.Environment.IsDevelopment()));
}

// No UseForwardedHeaders is configured in this pipeline, so the only trustworthy client-IP signal
// is the direct socket address — reading X-Forwarded-For here without a trusted-proxy setup would
// let a client spoof its own rate-limit partition.
static string GetClientIp(HttpContext context) =>
    context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

// Authenticated requests are partitioned per-user (so one user's usage across devices/IPs shares a
// single budget); anonymous requests fall back to IP.
static string GetDefaultPartitionKey(HttpContext context)
{
    if (context.User?.Identity?.IsAuthenticated == true)
    {
        var userId = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(userId))
            return $"user:{userId}";
    }
    return $"ip:{GetClientIp(context)}";
}

// Add Configuration Options
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("JwtOptions"));
builder.Services.Configure<ResendEmailOptions>(builder.Configuration.GetSection("ResendEmailOptions"));
builder.Services.Configure<RedisOptions>(builder.Configuration.GetSection("RedisOptions"));
builder.Services.Configure<AppSettings>(builder.Configuration.GetSection("AppSettings"));

// Add DbContext
builder.Services.AddDbContext<ShmsDbContext>(options =>
{
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"));
    options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning));
});

// Add Redis for Distributed Caching
builder.Services.AddStackExchangeRedisCache(options =>
{
    options.Configuration = builder.Configuration["RedisOptions:Configuration"];
    options.InstanceName = builder.Configuration["RedisOptions:InstanceName"];
});
// AddStackExchangeRedisCache above only exposes IDistributedCache — it does not register
// IConnectionMultiplexer itself, but CacheHelper.RemoveByPrefixAsync needs raw SCAN access for
// prefix-based bulk invalidation, so it's registered explicitly here against the same connection.
builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
    StackExchange.Redis.ConnectionMultiplexer.Connect(builder.Configuration["RedisOptions:Configuration"]!));
builder.Services.AddScoped<ICacheHelper, CacheHelper>();

// Add Repositories
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();

// Add Services
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPortalAuthService, PortalAuthService>();
// One row per signed-in device (UserSessions). Every sign-in, renewal and sign-out goes through this.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ISessionStore, SessionStore>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddScoped<INewDeviceAlert, NewDeviceAlert>();   // new-device email + bell notification

// Weekly shared password — singleton in-memory plaintext cache + scoped service + hourly rotation scheduler
builder.Services.AddSingleton<IWeeklyPasswordPlaintextCache, WeeklyPasswordPlaintextCache>();
builder.Services.AddScoped<IWeeklyPasswordService, WeeklyPasswordService>();

// Weekly client-portal support password — same pattern, completely separate instances
builder.Services.AddSingleton<IWeeklyClientPasswordPlaintextCache, WeeklyClientPasswordPlaintextCache>();
builder.Services.AddScoped<IWeeklyClientPasswordService, WeeklyClientPasswordService>();

// Portal Services
builder.Services.AddScoped<ILandlordService, LandlordService>();
builder.Services.AddScoped<IAgentService, AgentService>();
builder.Services.AddScoped<ITenantService, TenantService>();
builder.Services.AddScoped<HouseService>();
builder.Services.AddScoped<FlatService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<ITokenBlacklistService, TokenBlacklistService>();
builder.Services.AddScoped<IFrontendUrlService, FrontendUrlService>();
builder.Services.AddScoped<TenantQueryService>();
builder.Services.AddScoped<PaymentQueryService>();
builder.Services.AddScoped<HouseQueryService>();
builder.Services.AddScoped<VacateQueryService>();
builder.Services.AddScoped<ComplaintQueryService>();
builder.Services.AddScoped<LandlordQueryService>();
builder.Services.AddScoped<AgentQueryService>();
builder.Services.AddScoped<RewardTransactionQueryService>();
builder.Services.AddScoped<ServiceChargeQueryService>();
builder.Services.AddScoped<RefundQueryService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Payment.LeavingBalanceService>();
builder.Services.AddScoped<DeductionQueryService>();
builder.Services.AddScoped<ForfeitedAdvanceQueryService>();
builder.Services.AddScoped<ExpenseQueryService>();
builder.Services.AddScoped<ListingViewingSessionQueryService>();
builder.Services.AddScoped<ExplorerInterestQueryService>();
builder.Services.AddScoped<IReportRenderer, ReportRenderer>();
builder.Services.AddScoped<IReceiptRenderer, ReceiptRenderer>();
builder.Services.AddScoped<TenantReportBuilder>();
builder.Services.AddScoped<PaymentReportBuilder>();
builder.Services.AddScoped<HouseReportBuilder>();
builder.Services.AddScoped<VacateReportBuilder>();
builder.Services.AddScoped<OverdueReportBuilder>();
builder.Services.AddScoped<ComplaintReportBuilder>();
builder.Services.AddScoped<LandlordReportBuilder>();
builder.Services.AddScoped<AgentReportBuilder>();
builder.Services.AddScoped<RewardReportBuilder>();
builder.Services.AddScoped<ServiceChargeReportBuilder>();
builder.Services.AddScoped<ComplaintChargeReportBuilder>();
builder.Services.AddScoped<RefundReportBuilder>();
builder.Services.AddScoped<LeavingBalanceReportBuilder>();
builder.Services.AddScoped<DeductionReportBuilder>();
builder.Services.AddScoped<ForfeitedAdvanceReportBuilder>();
builder.Services.AddScoped<ExpenseReportBuilder>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.ComplaintAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.FinancialStandingService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.RefundAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.DeductionAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.ServiceChargeAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.ExpenseAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.SessionAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.ExplorerInterestAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.RewardAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.ForfeitedAdvanceAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.AgreementAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.PaymentAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.OverdueAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.AgentAnalyticsService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Analytics.LandlordAnalyticsService>();
// RentCollectionHelper is a static class (pure functions over an IQueryable<Payment> passed in) —
// no DI registration needed or possible.
builder.Services.AddScoped<ListingReportBuilder>();
builder.Services.AddScoped<SessionReportBuilder>();
builder.Services.AddScoped<ExplorerInterestReportBuilder>();
builder.Services.AddScoped<AgreementReportBuilder>();

// Register HttpClient factory and EmailService
builder.Services.AddHttpClient();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddSingleton<ShmsBackend.Api.Services.Security.ISecurityEventService, ShmsBackend.Api.Services.Security.SecurityEventService>();
builder.Services.AddSingleton<ShmsBackend.Api.Services.Security.IThreatGuard, ShmsBackend.Api.Services.Security.ThreatGuardService>();
builder.Services.AddSingleton<ShmsBackend.Api.Services.Security.ISecretProtector, ShmsBackend.Api.Services.Security.SecretProtector>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Security.IRecoveryRequestService, ShmsBackend.Api.Services.Security.RecoveryRequestService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Security.IAuthenticatorService, ShmsBackend.Api.Services.Security.AuthenticatorService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Security.ILoginOtpService, ShmsBackend.Api.Services.Security.LoginOtpService>();
builder.Services.AddScoped<INotificationPreferenceService, NotificationPreferenceService>();
builder.Services.AddScoped<IAgreementService, AgreementService>();

// M-Pesa
builder.Services.Configure<MpesaConfig>(builder.Configuration.GetSection("Mpesa"));
builder.Services.Configure<MpesaB2CConfig>(builder.Configuration.GetSection("MpesaB2C"));
builder.Services.AddHttpClient("Mpesa", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<IMpesaService, MpesaService>();
builder.Services.AddSingleton<IMpesaB2CService, MpesaB2CService>();
builder.Services.AddScoped<IReversalService, ReversalService>();
builder.Services.AddScoped<IPayoutService, PayoutService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Security.IStepUpService, ShmsBackend.Api.Services.Security.StepUpService>();
builder.Services.AddScoped<IPaymentDistributionService, PaymentDistributionService>();
builder.Services.AddScoped<VacateOwedCalculator>();
builder.Services.AddScoped<VacateNoticeService>();
builder.Services.AddScoped<VacateClosureService>();
builder.Services.AddScoped<IRewardService, RewardService>();
builder.Services.AddScoped<IPaymentService, PaymentService>();
builder.Services.AddHostedService<PaymentSchedulerService>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Payment.ReconciliationScanner>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Payment.ReconciliationHealer>();
builder.Services.AddScoped<ShmsBackend.Api.Services.Payment.ConfirmedPaymentRecorder>();
builder.Services.AddHostedService<ShmsBackend.Api.Services.Payment.ReconciliationWatcherService>();
builder.Services.AddHostedService<ShmsBackend.Api.Services.Payment.PromptAutoCheckService>();
builder.Services.AddSingleton<ShmsBackend.Api.Services.Payment.MoveOutReminderSchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ShmsBackend.Api.Services.Payment.MoveOutReminderSchedulerService>());
builder.Services.AddSingleton<ComplaintReminderSchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ComplaintReminderSchedulerService>());
builder.Services.AddSingleton<SessionSchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionSchedulerService>());
builder.Services.AddHostedService<WeeklyPasswordSchedulerService>();
builder.Services.AddHostedService<WeeklyClientPasswordSchedulerService>();
builder.Services.AddHostedService<PreRegistrationExpirySchedulerService>();
builder.Services.AddHostedService<SessionCleanupSchedulerService>();   // deletes session rows ended over 90 days ago
builder.Services.AddHostedService<ShmsBackend.Api.Services.Security.AuthenticatorDeadlineSchedulerService>();

// Add JWT Authentication
var jwtOptions = builder.Configuration.GetSection("JwtOptions").Get<JwtOptions>();
// A short signing secret can be guessed offline from any captured token, which would let someone forge logins.
if (string.IsNullOrWhiteSpace(jwtOptions?.Secret) || Encoding.UTF8.GetByteCount(jwtOptions.Secret) < 32)
    throw new InvalidOperationException("JwtOptions:Secret must be at least 32 characters. Set a long random value as a secret.");

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        RequireSignedTokens = true,
        RequireExpirationTime = true,
        // Only the algorithm we issue with. Blocks "alg: none" and algorithm-swap tricks.
        ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
        ValidIssuer = jwtOptions!.Issuer,
        ValidAudience = jwtOptions.Audience,
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(jwtOptions.Secret)),
        ClockSkew = TimeSpan.Zero,
        RoleClaimType = ClaimTypes.Role
    };

    // Configure JWT for SignalR
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;

            if (!string.IsNullOrEmpty(accessToken) &&
                path.StartsWithSegments("/hubs"))
            {
                context.Token = accessToken;
            }
            return Task.CompletedTask;
        },
        // A valid signature is not enough: the account must still exist and be active. This is what makes
        // deactivating, deleting or locking someone take effect within a minute instead of at token expiry.
        OnTokenValidated = async context =>
        {
            if (!Guid.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            {
                context.Fail("Invalid token");
                return;
            }
            var cache = context.HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var cacheKey = $"auth:active:{userId}";
            if (!cache.TryGetValue(cacheKey, out bool active))
            {
                var db = context.HttpContext.RequestServices.GetRequiredService<ShmsDbContext>();
                active = await db.Admins.AsNoTracking().AnyAsync(a => a.Id == userId && a.IsActive && !a.IsDeleted && !a.IsLockedOut)
                      || await db.PortalUsers.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive && !u.IsDeleted && !u.IsLockedOut);
                cache.Set(cacheKey, active, TimeSpan.FromSeconds(60));
            }
            if (!active) { context.Fail("Account is not active"); return; }

            // The device session must still be open: logging out, "sign out everywhere", deactivation and the session's
            // end time all stop the access token on the next request (within the 60-second cache), not at token expiry.
            // Tokens issued before sessions existed carry no session id and simply run out (60 minutes at most).
            var sidValue = context.Principal?.FindFirstValue(TokenService.SessionClaim);
            if (sidValue != null)
            {
                if (!Guid.TryParse(sidValue, out var sid)) { context.Fail("Invalid token"); return; }
                var sidKey = SessionStore.OpenCacheKey(sid);
                if (!cache.TryGetValue(sidKey, out bool open))
                {
                    var sessions = context.HttpContext.RequestServices.GetRequiredService<ISessionStore>();
                    open = await sessions.IsOpenAsync(sid);
                    cache.Set(sidKey, open, TimeSpan.FromSeconds(60));
                }
                if (!open) context.Fail("Session ended");
            }
        }
    };
});

// Add Authorization with Policies
builder.Services.AddAuthorization(options =>
{
    // Default-deny: any endpoint without an attribute needs a signed-in user.
    // Public endpoints must say [AllowAnonymous] explicitly.
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    // Admin hierarchy policies
    options.AddPolicy("SuperAdminOnly", policy =>
        policy.RequireRole("SuperAdmin"));

    options.AddPolicy("AdminAndAbove", policy =>
        policy.RequireRole("SuperAdmin", "Admin"));

    options.AddPolicy("CanViewUsers", policy =>
        policy.RequireRole("SuperAdmin", "Admin", "Manager", "Accountant", "Secretary"));

    options.AddPolicy("CanCreateUsers", policy =>
        policy.RequireRole("SuperAdmin", "Admin"));

    options.AddPolicy("CanUpdateUsers", policy =>
        policy.RequireRole("SuperAdmin", "Admin"));

    options.AddPolicy("CanDeleteUsers", policy =>
        policy.RequireRole("SuperAdmin"));

    options.AddPolicy("CanToggleUserStatus", policy =>
        policy.RequireRole("SuperAdmin"));

    // Portal policies
    options.AddPolicy("PortalUser", policy =>
        policy.RequireRole("Landlord", "Agent", "Tenant", "Explorer"));

    options.AddPolicy("PortalAdminOrStaff", policy =>
        policy.RequireRole("SuperAdmin", "Admin", "Secretary", "Manager"));
});

// Add Rate Limiting
// Limits are configurable under "RateLimiting" in appsettings (PermitLimit + WindowSeconds per policy);
// the defaults below apply when a key is absent. Limits are per process (in-memory): with several API
// instances behind a load balancer each instance keeps its own counters.
int RlInt(string key, int fallback) => int.TryParse(builder.Configuration[$"RateLimiting:{key}"], out var v) && v > 0 ? v : fallback;

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.OnRejected = async (context, cancellationToken) =>
    {
        // Sliding-window leases don't always carry a retry hint; fall back to a safe 30 s so clients
        // always get a Retry-After value.
        var retrySeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? (int)Math.Ceiling(retryAfter.TotalSeconds)
            : 30;
        context.HttpContext.Response.Headers.RetryAfter = Math.Max(1, retrySeconds).ToString();
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            success = false,
            message = "Too many requests. Please try again shortly."
        }, cancellationToken);
    };

    // Per-IP sliding window (no boundary burst): used for anonymous, abuse-prone endpoints.
    void IpPolicy(string name, string key, int permit, int windowSeconds) =>
        options.AddPolicy(name, httpContext =>
            RateLimitPartition.GetSlidingWindowLimiter(
                partitionKey: $"{name}:ip:{GetClientIp(httpContext)}",
                factory: _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = RlInt($"{key}:PermitLimit", permit),
                    Window = TimeSpan.FromSeconds(RlInt($"{key}:WindowSeconds", windowSeconds)),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0
                }));

    // Per-user (falls back to IP when anonymous) sliding window.
    void UserPolicy(string name, string key, int permit, int windowSeconds) =>
        options.AddPolicy(name, httpContext =>
            RateLimitPartition.GetSlidingWindowLimiter(
                partitionKey: $"{name}:{GetDefaultPartitionKey(httpContext)}",
                factory: _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = RlInt($"{key}:PermitLimit", permit),
                    Window = TimeSpan.FromSeconds(RlInt($"{key}:WindowSeconds", windowSeconds)),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0
                }));

    // Applied via [EnableRateLimiting("strict")] on anonymous public-listing interactions and session
    // booking — 10/min per IP, regardless of auth state.
    options.AddPolicy("strict", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"ip:{GetClientIp(httpContext)}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = RlInt("Strict:PermitLimit", 10),
                Window = TimeSpan.FromSeconds(RlInt("Strict:WindowSeconds", 60)),
                QueueLimit = 0
            }));

    // Credential endpoints (login, pre-login, OTP verify, token refresh). Account lockout after
    // repeated failures already exists; this stops one IP from spraying many accounts.
    IpPolicy("auth", "Auth", 10, 60);
    // Email/OTP-sending and account-creation endpoints (reset requests, register, verify, set password):
    // stops email bombing and mass sign-ups.
    IpPolicy("auth-sensitive", "AuthSensitive", 10, 600);
    // M-Pesa STK push initiate/retry: one user cannot flood the customer's phone.
    UserPolicy("payment", "Payment", 6, 60);
    // Reports and analytics run heavy aggregate queries.
    UserPolicy("heavy", "Heavy", 120, 60);
    // M-Pesa callback: Safaricom posts from a few IPs, so the ceiling is generous.
    IpPolicy("callback", "Callback", 600, 60);

    // Default for everything else: signed-in users share one budget across devices; anonymous
    // traffic is limited per IP, lower than signed-in.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var signedIn = httpContext.User?.Identity?.IsAuthenticated == true;
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetDefaultPartitionKey(httpContext),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = signedIn ? RlInt("Global:SignedInPerMinute", 1000) : RlInt("Global:AnonymousPerMinute", 300),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
});

// Behind a reverse proxy / load balancer the socket address is the proxy's, so every visitor would share
// one rate-limit bucket. List the proxy under ForwardedHeaders:KnownProxies (array of IPs) to trust its
// X-Forwarded-For; when empty nothing is trusted and the socket address is used.
var knownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>();
if (knownProxies.Length > 0)
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
        foreach (var ip in knownProxies) o.KnownProxies.Add(System.Net.IPAddress.Parse(ip));
    });
}

// Add CORS
// Origins come from Cors:AllowedOrigins (appsettings / environment variables). In Development the
// localhost and dev-tunnel origins are always added so the portals keep working through the tunnel.
var devOrigins = new[]
{
    "http://localhost:4200", "http://localhost:4201", "http://localhost:4202",
    "https://n6lscp1j-4200.eun1.devtunnels.ms", "https://n6lscp1j-4201.eun1.devtunnels.ms", "https://n6lscp1j-4202.eun1.devtunnels.ms"
};
// The installed Romah phone app (Capacitor) always calls from these fixed addresses: https://localhost on Android,
// capacitor://localhost on iPhone. They are added in every environment; no other localhost address is.
var phoneAppOrigins = new[] { "https://localhost", "capacitor://localhost" };
static bool IsLocalOrigin(string o) =>
    Uri.TryCreate(o, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".devtunnels.ms", StringComparison.OrdinalIgnoreCase));
var isDev = builder.Environment.IsDevelopment();
var corsOrigins = (builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>())
    .Select(o => (o ?? "").Trim().TrimEnd('/'))
    .Where(o => !string.IsNullOrWhiteSpace(o) && !o.Contains("your-production-frontend") && o != "*")
    .Where(o => isDev || !IsLocalOrigin(o))          // outside Development, localhost / dev-tunnel origins are never allowed
    .Concat(isDev ? devOrigins : Array.Empty<string>())
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();
if (corsOrigins.Length == 0)
{
    // Fail closed: a production start without the real portal addresses must not silently allow anything.
    if (!isDev) throw new InvalidOperationException("Cors:AllowedOrigins must list the management and client portal addresses (https only) in this environment.");
    corsOrigins = devOrigins;
}
// After the check above, so the phone app's addresses never count as "the portal addresses are set".
corsOrigins = corsOrigins.Concat(phoneAppOrigins).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
builder.Services.AddSingleton<ShmsBackend.Api.Services.Security.PayloadEncryptionService>();
builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontends", policy =>
    {
        policy.WithOrigins(corsOrigins)
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials()
            .WithExposedHeaders("Server-Timing", "Retry-After");
    });
});

// Compress JSON responses (Brotli/gzip): large list and chart payloads shrink several-fold, which
// matters most on slow mobile links and through tunnels/proxies.
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.AddMemoryCache();

// Add Controllers
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new UtcDateTimeConverter());
    })
    // A refused field (for example "must be a whole number of shillings") used to come back only inside "errors",
    // and screens that show "message" showed nothing (staff complaint billing, 1 Jan 2027). Same reply, plus
    // success = false and message = the first problem in plain words. "errors" is kept for screens that read it.
    .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = ctx =>
    {
        var errors = ctx.ModelState
            .Where(e => e.Value?.Errors.Count > 0)
            .ToDictionary(e => e.Key, e => e.Value!.Errors.Select(x => string.IsNullOrWhiteSpace(x.ErrorMessage) ? "Not a valid value." : x.ErrorMessage).ToArray());
        var first = errors.Values.SelectMany(v => v).FirstOrDefault() ?? "Some details are not valid.";
        // Field names like "BillableAmount" read badly on screen; the message itself already names the field.
        return new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new
        {
            success = false,
            message = first,
            title = "One or more validation errors occurred.",
            status = 400,
            errors
        });
    });

// Add SignalR
builder.Services.AddSignalR();

// Add Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "SHMS Backend API",
        Version = "v1",
        Description = "Student Housing Management System Backend API"
    });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();
// Complaint emails go out in the background (their own scope), so a tenant's tap never waits on the mail server.
ShmsBackend.Api.Helpers.ComplaintMail.UseBackground(app.Services.GetRequiredService<IServiceScopeFactory>());

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "SHMS Backend API v1");
        c.RoutePrefix = "swagger";
    });
}

if (knownProxies.Length > 0) app.UseForwardedHeaders();
app.UseResponseCompression();

// Security headers on every API response (API serves JSON, so the CSP is the strictest form).
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var h = context.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        h["Cross-Origin-Resource-Policy"] = "cross-origin"; // portals on other origins read the API
        // Frame blocking + CSP only for JSON: file responses (PDFs, images) may be previewed in an iframe.
        var isJson = context.Response.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true;
        if (isJson)
        {
            h["X-Frame-Options"] = "DENY";
            h["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        }
        // Authenticated API responses carry personal or financial data: no storage by shared caches.
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api") && !path.Value!.Contains("/public", StringComparison.OrdinalIgnoreCase)
            && !h.ContainsKey("Cache-Control"))
            h["Cache-Control"] = "no-store";
        return Task.CompletedTask;
    });
    await next();
});


// TEMPORARILY DISABLED for VS Code Dev Tunnel testing — port 5001 (HTTP) is being used
// because port 7001 (HTTPS) breaks TLS/SNI through the tunnel. This redirect was sending
// tunnel traffic back to the broken HTTPS port, causing CORS preflights to fail silently.
// RESTORE THIS before production: app.UseHttpsRedirection();
// Turn on with Security:UseHttpsRedirection=true (and keep it off for the dev tunnel).
if (builder.Configuration.GetValue<bool>("Security:UseHttpsRedirection"))
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseStaticFiles();
app.UseRouting();
app.UseCors("Frontends");

// Blocked IPs are turned away first (cheapest possible rejection); the guard watches results after each request.
app.UseMiddleware<ShmsBackend.Api.Middleware.ThreatGuardMiddleware>();

// Always-on payload encryption: every /api request/response body is encrypted (see PayloadEncryptionMiddleware).
// Exception + logging middleware sit INSIDE it so error responses are encrypted too and logs never see ciphertext-only noise.
app.UseMiddleware<ShmsBackend.Api.Middleware.PayloadEncryptionMiddleware>();
app.UseMiddleware<ExceptionMiddleware>();
app.UseMiddleware<LoggingMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<TokenValidationMiddleware>();
app.UseMiddleware<ShmsBackend.Api.Middleware.LockdownMiddleware>();
app.UseMiddleware<ShmsBackend.Api.Middleware.PrivilegedIpMiddleware>();
app.UseMiddleware<ShmsBackend.Api.Middleware.TermsAcceptanceMiddleware>();
app.UseRateLimiter();

// Fail fast if the encryption key is missing in non-development environments.
app.Services.GetRequiredService<ShmsBackend.Api.Services.Security.PayloadEncryptionService>();

_ = app.Services.GetRequiredService<ShmsBackend.Api.Services.Security.IThreatGuard>().GetSettingsAsync(true);

app.MapControllers();

// Map SignalR Hub
app.MapHub<NotificationHub>("/hubs/notifications");

// Last resort for a SuperAdmin who has lost the phone and every recovery code (and the other SuperAdmin cannot help):
//   dotnet run --project src/ShmsBackend.Api -- reset-superadmin-authenticator someone@example.com
// Needs access to the server and its database, so it is not reachable from the internet. It is written to the security log.
if (args.Length == 2 && args[0] == "reset-superadmin-authenticator")
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();
    var email = args[1].Trim().ToLowerInvariant();
    var target = await db.Admins.FirstOrDefaultAsync(a => a.Email.ToLower() == email && a.UserType == ShmsBackend.Data.Enums.UserType.SuperAdmin && !a.IsDeleted);
    if (target == null) { Console.WriteLine("No SuperAdmin account with that email."); return; }
    target.TotpSecretEnc = null; target.TotpEnabledAt = null; target.TotpLastStep = 0;
    target.RecoveryRequestedAt = null;
    // Signed out on every device: whoever holds the old phone must not stay in.
    await scope.ServiceProvider.GetRequiredService<ISessionStore>().EndAllAsync(target.Id, SessionKinds.Admin, SessionEndReasons.AuthenticatorReset);
    db.AdminRecoveryCodes.RemoveRange(db.AdminRecoveryCodes.Where(r => r.AdminId == target.Id));
    foreach (var c in db.LoginChallenges.Where(c => c.AdminId == target.Id && c.UsedAt == null && !c.Burned)) c.Burned = true;
    await db.SaveChangesAsync();
    await scope.ServiceProvider.GetRequiredService<ShmsBackend.Api.Services.Security.ISecurityEventService>().RecordAsync(
        "Access", "AuthenticatorReset", "High",
        $"The authenticator of the SuperAdmin account {target.Email} was reset from the server command line. It must be set up again at the next sign-in.", null, "Server");
    Console.WriteLine("Authenticator reset. The account must set it up again at its next sign-in.");
    return;
}

app.Run();
