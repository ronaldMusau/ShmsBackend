using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShmsBackend.Api.Models.DTOs.Notification;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;

namespace ShmsBackend.Api.Controllers;

[ApiController]
[Route("api/notifications")]
[Authorize]
public class NotificationController : ControllerBase
{
    private readonly INotificationService _notificationService;
    private readonly ShmsDbContext _db;

    public NotificationController(INotificationService notificationService, ShmsDbContext db)
    {
        _notificationService = notificationService;
        _db = db;
    }

    private string GetUserId() =>
        User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty;

    private NotificationAudience? GetUserRole()
    {
        var role = User.FindFirst(ClaimTypes.Role)?.Value;
        if (string.IsNullOrEmpty(role)) return null;
        return Enum.TryParse<NotificationAudience>(role, out var audience) ? audience : (NotificationAudience?)null;
    }

    // GET /api/notifications
    [HttpGet]
    public async Task<IActionResult> GetMyNotifications()
    {
        var userId = GetUserId();
        var notifications = await _notificationService.GetForUserAsync(userId, GetUserRole());
        return Ok(new { success = true, data = notifications });
    }

    // GET /api/notifications/unread-count
    [HttpGet("unread-count")]
    public async Task<IActionResult> GetUnreadCount()
    {
        var userId = GetUserId();
        var count = await _notificationService.GetUnreadCountAsync(userId, GetUserRole());
        return Ok(new { unreadCount = count });
    }

    // GET /api/notifications/{id}/target
    /// <summary>
    /// Whether the record a notification points at still exists (1 Jan 2027: a notification opens a page only when there is
    /// something real to open). Tapping it in any portal or the app asks this first: gone = "This is no longer available".
    /// Only the signed-in person's own notifications are answered. Whether they may open the record is still
    /// decided by that record's own page.
    /// </summary>
    [HttpGet("{id:guid}/target")]
    public async Task<IActionResult> Target(Guid id)
    {
        var userId = GetUserId();
        var n = await _db.Notifications.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.TargetUserId == userId);
        if (n == null) return NotFound(new { success = false, message = "Notification not found." });
        if (string.IsNullOrEmpty(n.EntityType)) return Ok(new { success = true, data = new { opens = false, exists = false } });
        if (n.EntityId == null) return Ok(new { success = true, data = new { opens = true, exists = true } });

        var eid = n.EntityId.Value;
        // A tenant who came back for a new tenancy can't open the requests, notices or payments of the earlier one, so
        // their old notifications say "no longer available" instead of opening an empty page (1 Jan 2027).
        int? cycle = null;
        if (GetUserRole() == NotificationAudience.Tenant && Guid.TryParse(userId, out var tenantId))
            cycle = await _db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => (int?)t.TenancyCycle).FirstOrDefaultAsync();
        bool? exists = n.EntityType switch
        {
            "Complaint" => await _db.Complaints.AnyAsync(x => x.Id == eid && (cycle == null || x.TenancyCycle == cycle)),
            "Vacate" => await _db.VacateRequests.AnyAsync(x => x.Id == eid && (cycle == null || x.TenancyCycle == cycle)),
            "Flat" or "FlatEdit" => await _db.Flats.AnyAsync(x => x.Id == eid),
            "Payment" or "PaymentReversed" or "PointsEarned" => await _db.Payments.AnyAsync(x => x.Id == eid && (cycle == null || x.TenancyCycle == cycle)),
            "ListingViewingSession" => await _db.ListingViewingSessions.AnyAsync(x => x.Id == eid),
            "ExplorerInterest" => await _db.ExplorerInterests.AnyAsync(x => x.Id == eid),
            "Payout" => await _db.B2CPayouts.AnyAsync(x => x.Id == eid),
            "Reversal" => await _db.ReversalRequests.AnyAsync(x => x.Id == eid),
            _ => null
        };
        // A type this check doesn't know is left to the screen (it only links the types it has a page for).
        return Ok(new { success = true, data = new { opens = true, exists = exists ?? true } });
    }

    // PATCH /api/notifications/{id}/read
    [HttpPatch("{id:guid}/read")]
    public async Task<IActionResult> MarkAsRead(Guid id)
    {
        var userId = GetUserId();
        var result = await _notificationService.MarkAsReadAsync(id, userId);
        if (!result) return NotFound(new { success = false, message = "Notification not found." });
        return Ok(new { success = true });
    }

    // PATCH /api/notifications/read-all
    [HttpPatch("read-all")]
    public async Task<IActionResult> MarkAllAsRead()
    {
        var userId = GetUserId();
        await _notificationService.MarkAllAsReadAsync(userId, GetUserRole());
        return Ok(new { success = true });
    }

    // DELETE /api/notifications/{id}
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var userId = GetUserId();
        var result = await _notificationService.DeleteAsync(id, userId);
        if (!result) return NotFound(new { success = false, message = "Notification not found." });
        return Ok(new { success = true });
    }

    // DELETE /api/notifications/clear-all
    [HttpDelete("clear-all")]
    public async Task<IActionResult> ClearAll()
    {
        var userId = GetUserId();
        await _notificationService.DeleteAllAsync(userId, GetUserRole());
        return Ok(new { success = true });
    }

    // PATCH /api/notifications/bulk/read
    [HttpPatch("bulk/read")]
    [Authorize]
    public async Task<IActionResult> MarkBulkAsRead([FromBody] BulkNotificationIdsDto dto)
    {
        var userId = GetUserId();
        await _notificationService.MarkBulkAsReadAsync(userId, dto.Ids);
        return Ok(new { success = true });
    }

    // POST /api/notifications/bulk/delete
    [HttpPost("bulk/delete")]
    [Authorize]
    public async Task<IActionResult> DeleteBulk([FromBody] BulkNotificationIdsDto dto)
    {
        var userId = GetUserId();
        await _notificationService.DeleteBulkAsync(userId, dto.Ids);
        return Ok(new { success = true });
    }
}
