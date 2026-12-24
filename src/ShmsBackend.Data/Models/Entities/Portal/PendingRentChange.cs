using System;

namespace ShmsBackend.Data.Models.Entities.Portal;

public class PendingRentChange
{
    public Guid Id { get; set; }
    public Guid HouseId { get; set; }
    public House? House { get; set; }
    public decimal NewRentFee { get; set; }
    public decimal NewDepositFee { get; set; }
    /// <summary>The house's rent and deposit when the change was made, so months before EffectiveMonth keep
    /// the old price even after the change has applied (null on changes made before this was recorded).</summary>
    public decimal? OldRentFee { get; set; }
    public decimal? OldDepositFee { get; set; }
    public int EffectiveMonth { get; set; }
    public int EffectiveYear { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? AppliedAt { get; set; }
    public DateTime? ReminderSentAt { get; set; }
    public Guid CreatedByUserId { get; set; }
}
