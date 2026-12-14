using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;

namespace ShmsBackend.Api.Services.Auth;

/// <summary>
/// Tells a person their account was signed in on a device it has never used: an email with a "Change my password" link,
/// and a bell notification on their other devices. Both always go out (security), whatever the notification preferences.
/// Never stops a sign-in: any failure here is logged and swallowed.
/// </summary>
public interface INewDeviceAlert
{
    Task SendAsync(Guid userId, string email, string firstName, bool isPortalUser, NewSession session);
}

public class NewDeviceAlert : INewDeviceAlert
{
    private readonly IEmailService _email;
    private readonly INotificationService _notifications;
    private readonly IFrontendUrlService _urls;
    private readonly ILogger<NewDeviceAlert> _logger;

    public NewDeviceAlert(IEmailService email, INotificationService notifications, IFrontendUrlService urls, ILogger<NewDeviceAlert> logger)
    {
        _email = email; _notifications = notifications; _urls = urls; _logger = logger;
    }

    public async Task SendAsync(Guid userId, string email, string firstName, bool isPortalUser, NewSession session)
    {
        if (!session.IsNewDevice) return;
        var device = string.IsNullOrWhiteSpace(session.DeviceName) ? "an unknown device" : session.DeviceName!;
        var changePassword = isPortalUser
            ? $"{_urls.GetPortalBaseUrl().TrimEnd('/')}/public/forgot-password"
            : $"{_urls.GetBaseUrl().TrimEnd('/')}/forgot-password";

        try
        {
            await _email.SendNewDeviceSignInEmailAsync(email, firstName,
                new NewDeviceSignInEmail(device, DateTime.UtcNow, session.IpAddress, changePassword),
                userId.ToString(), isPortalUser);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "New-device email could not be sent for user {UserId}", userId);
        }

        try
        {
            await _notifications.SendForcedToUserAsync(userId.ToString(),
                $"New sign-in on {device}. If this was not you, change your password now: it signs you out everywhere.",
                "security");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "New-device notification could not be sent for user {UserId}", userId);
        }
    }
}
