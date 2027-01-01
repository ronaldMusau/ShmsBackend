using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Data.Context;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Models.Enums;

namespace ShmsBackend.Api.Services.Payment;

public class PaymentSchedulerService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<PaymentSchedulerService> _logger;
    private DateTime? _lastMonthlyGenerationDate;   // last SUCCESSFUL generation
    private DateTime? _lastMonthlyAttempt;
    private DateTime? _lastOverdueCheckDate;
    private DateTime? _lastReminderDate;
    private DateTime? _lastVacateStatusFlipDate;
    private DateTime? _lastVacateAutoCloseRun;
    private DateTime? _lastRentReminderDate;

    public PaymentSchedulerService(
        IServiceProvider serviceProvider,
        ILogger<PaymentSchedulerService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Payment Scheduler Service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;     // for time spans (stuck prompts, every-15-minutes jobs)
                var eat = ShmsBackend.Api.Utilities.Eat.Now;      // every calendar and clock-time rule runs on Nairobi time (Ronald, 1 Jan 2027)

                // Create the month's rent rows. Not tied to a time window any more: it runs as soon as the API is
                // up and has not yet succeeded this month, so a restart (or downtime) on the 1st cannot skip a month.
                if (MonthlyGenerationPlan.IsDue(eat, _lastMonthlyGenerationDate, _lastMonthlyAttempt))
                {
                    _lastMonthlyAttempt = eat;
                    try
                    {
                        await RunMonthlyGeneration();
                        _lastMonthlyGenerationDate = eat;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Monthly payment generation failed; will retry in {Minutes} minutes",
                            MonthlyGenerationPlan.RetryAfter.TotalMinutes);
                    }
                }

                // Run the overdue check once a day from 11:00 Nairobi. It used to run only in the two minutes
                // after 08:00, so a day was skipped when the API was not running then. Running again after a restart is
                // safe: rows already Overdue are not picked again, so no notice goes twice.
                if (eat.Hour >= 11 && _lastOverdueCheckDate?.Date != eat.Date)
                {
                    await RunOverdueCheck();
                    _lastOverdueCheckDate = eat.Date;
                }

                // Run payment reminders daily at 12:00 Nairobi
                if (eat.Hour == 12 && eat.Minute >= 0 && eat.Minute < 2
                    && _lastReminderDate?.Date != eat.Date)
                {
                    await RunPaymentReminders();
                    _lastReminderDate = eat.Date;
                }

                // Run rent change reminders daily at 12:15 Nairobi, avoiding the 12:00 payment-reminders slot
                if (eat.Hour == 12 && eat.Minute >= 15 && eat.Minute < 17
                    && _lastRentReminderDate?.Date != eat.Date)
                {
                    await RunRentChangeReminders();
                    _lastRentReminderDate = eat.Date;
                }

                // Flip Active tenants to SettlingVacate daily at 13:00 Nairobi
                if (eat.Hour == 13 && eat.Minute >= 0 && eat.Minute < 2
                    && _lastVacateStatusFlipDate?.Date != eat.Date)
                {
                    await RunVacateStatusFlip();
                    _lastVacateStatusFlipDate = eat.Date;
                }

                // Auto-close tenancies whose vacate month has passed and who owe nothing (no arrears, settlement
                // or refund marked paid). Every 15 minutes, so a tenant who clears their arrears or a refund
                // is moved to the Vacated list shortly after, without anyone clicking anything.
                if (_lastVacateAutoCloseRun == null || now - _lastVacateAutoCloseRun.Value >= TimeSpan.FromMinutes(15))
                {
                    _lastVacateAutoCloseRun = now;
                    await RunVacateAutoClose();
                }

                // Auto-timeout payments stuck in Processing on every tick
                await RunStuckPaymentTimeout();

                // Wait 1 minute before next check
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in Payment Scheduler");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    private async Task RunMonthlyGeneration()
    {
        _logger.LogInformation("Running monthly payment generation");
        using var scope = _serviceProvider.CreateScope();
        var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();
        await paymentService.GenerateMonthlyPaymentsAsync();
    }

    private async Task RunOverdueCheck()
    {
        _logger.LogInformation("Running overdue payment check");
        using var scope = _serviceProvider.CreateScope();
        var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();
        await paymentService.CheckOverduePaymentsAsync();
    }

    private async Task RunRentChangeReminders()
    {
        _logger.LogInformation("Running rent change reminders");
        using var scope = _serviceProvider.CreateScope();
        var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();
        await paymentService.SendRentChangeRemindersAsync();
    }

    private async Task RunVacateStatusFlip()
    {
        _logger.LogInformation("Running vacate status flip");
        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();

        var now = ShmsBackend.Api.Utilities.Eat.Now;   // the vacate month is a Nairobi calendar month

        var tenants = await dbContext.Tenants
            .Where(t => (t.TenantStatus == TenantStatus.Active || t.TenantStatus == TenantStatus.Pending)
                && t.HasCompletedInitialPayment && !t.IsDeleted)
            .ToListAsync();

        var tenantIds = tenants.Select(t => t.Id).ToList();

        var vacatingTenantIds = await dbContext.VacateRequests
            .Where(r => tenantIds.Contains(r.TenantId)
                && !r.IsDeleted
                && r.Status != "Closed" && r.Status != "Cancelled"
                // A notice from a tenancy already closed out (ClosedAt) belongs to the past: a tenant who came back must be billed (1 Jan 2027).
                && r.ClosedAt == null
                && (r.VacateYear < now.Year || (r.VacateYear == now.Year && r.VacateMonth < now.Month)))
            .Select(r => r.TenantId)
            .Distinct()
            .ToListAsync();

        var toFlip = tenants.Where(t => vacatingTenantIds.Contains(t.Id)).ToList();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();   // same scope, same DbContext

        foreach (var tenant in toFlip)
        {
            tenant.TenantStatus = TenantStatus.SettlingVacate;
            // Portal access ends with the move-out month; balances are settled by staff on their behalf.
            await sessions.EndAllAsync(tenant.Id, SessionKinds.Portal, SessionEndReasons.TenancyEnded);
        }

        if (toFlip.Count > 0)
        {
            await dbContext.SaveChangesAsync();
            // The house is released now (public listing / vacant) unless a successor already holds it.
            var closure = scope.ServiceProvider.GetRequiredService<VacateClosureService>();
            foreach (var tenant in toFlip)
                await closure.ReleaseHouseAsync(tenant.Id);
        }

        _logger.LogInformation("Flipped {Count} tenants to SettlingVacate", toFlip.Count);
    }

    private async Task RunVacateAutoClose()
    {
        _logger.LogInformation("Running vacate auto-close sweep");
        using var scope = _serviceProvider.CreateScope();
        var closure = scope.ServiceProvider.GetRequiredService<VacateClosureService>();
        await closure.RunAutoCloseSweepAsync();
    }

    private async Task RunStuckPaymentTimeout()
    {
        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();

        var stuckThreshold = DateTime.UtcNow.AddMinutes(-2);
        var stuckAttempts = await dbContext.PaymentCheckoutAttempts
            .Where(a => a.AttemptStatus == "Processing" && a.CreatedAt < stuckThreshold)
            .ToListAsync();

        // ProcessedAt and RequestedDistributionAmount are deliberately left untouched: no callback was
        // received, so M-Pesa's real one may still arrive and must be applied (see ProcessCallbackAsync).
        // "Unconfirmed", not "Failed": M-Pesa has not said the payment failed, so the customer may still have paid.
        // The reconciliation check asks M-Pesa for the real answer; until then no second prompt is allowed.
        foreach (var attempt in stuckAttempts)
        {
            attempt.AttemptStatus = AttemptStatuses.Unconfirmed;
            attempt.ResultDesc = "Still confirming with M-Pesa (no callback yet)";
        }

        if (stuckAttempts.Count > 0)
        {
            await dbContext.SaveChangesAsync();
            _logger.LogInformation("Auto-timed out {Count} stuck checkout attempts", stuckAttempts.Count);
        }
    }

    private async Task RunPaymentReminders()
    {
        _logger.LogInformation("Running payment reminders");
        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();

        var now = ShmsBackend.Api.Utilities.Eat.Now;   // due dates are Nairobi calendar dates
        var reminderDate = now.AddDays(3).Date;

        var upcomingPayments = await context.Payments
            .Include(p => p.Tenant)
            .Include(p => p.House)
            .ThenInclude(h => h!.Flat)
            .Where(p => (p.PaymentStatus == PaymentTransactionStatus.Pending || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid) &&
                        p.DueDate.Date == reminderDate &&
                        !p.IsDeleted)
            .ToListAsync();

        // Group by tenant (mirrors CheckOverduePaymentsAsync's existing grouping pattern) so a tenant
        // with multiple payments due on the same reminder date gets ONE email, not one per payment row.
        var groups = upcomingPayments.Where(p => p.Tenant != null).GroupBy(p => p.TenantId);

        var groupCount = 0;
        foreach (var group in groups)
        {
            var tenant = group.First().Tenant!;
            var items = group.Select(p => (
                HouseNumber: p.House?.HouseNumber ?? "",
                FlatName: p.House?.Flat?.FlatName ?? "",
                AmountDue: p.Balance,
                DueDate: p.DueDate
            )).ToList();

            try
            {
                await emailService.SendPaymentRemindersGroupedEmailAsync(
                    tenant.Email, tenant.FirstName, items, tenant.Id.ToString(), true);
                groupCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send grouped reminder for tenant {TenantId}", tenant.Id);
            }
        }

        _logger.LogInformation("Sent {GroupCount} grouped payment reminders for {PaymentCount} payments", groupCount, upcomingPayments.Count);
    }
}
