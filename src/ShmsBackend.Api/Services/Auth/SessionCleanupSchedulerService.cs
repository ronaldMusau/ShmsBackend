namespace ShmsBackend.Api.Services.Auth;

/// <summary>
/// Keeps the UserSessions table small: deletes rows for sessions that ended (signed out, ended by staff or past their
/// end time) more than 90 days ago. Runs as soon as the API is up, then once a day. Open sessions are never touched.
/// Safe to repeat: a second run finds nothing new to delete.
/// </summary>
public class SessionCleanupSchedulerService : BackgroundService
{
    public static readonly TimeSpan KeepEndedFor = TimeSpan.FromDays(90);
    private static readonly TimeSpan RunInterval = TimeSpan.FromHours(24);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SessionCleanupSchedulerService> _logger;
    private DateTime? _lastRunTime;

    public SessionCleanupSchedulerService(IServiceProvider serviceProvider, ILogger<SessionCleanupSchedulerService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (_lastRunTime == null || now - _lastRunTime.Value >= RunInterval)
                {
                    using var scope = _serviceProvider.CreateScope();
                    var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
                    var removed = await sessions.PruneEndedBeforeAsync(now - KeepEndedFor);
                    if (removed > 0) _logger.LogInformation("Removed {Count} session row(s) that ended over 90 days ago", removed);
                    _lastRunTime = now;
                }
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in session clean-up");
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }
    }
}
