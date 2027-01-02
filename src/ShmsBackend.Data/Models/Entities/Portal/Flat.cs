using System;
using System.Collections.Generic;
using ShmsBackend.Data.Models.Interfaces;

namespace ShmsBackend.Data.Models.Entities.Portal;

public class Flat : ISoftDelete
{
    public Guid Id { get; set; }
    public string FlatName { get; set; } = string.Empty;
    public string? County { get; set; }
    public string? Constituency { get; set; }
    public string? Ward { get; set; }
    public string? GoogleMapsLink { get; set; }
    public int RentDueDay { get; set; } = 5;
    /// <summary>Months a new tenant cannot be billed for complaints; 0 = no grace period (the default).</summary>
    public int BillableGracePeriodMonths { get; set; } = 0;
    public int VacateNoticeDeadlineDay { get; set; } = 15;
    public bool SitDeposit { get; set; } = false;
    /// <summary>How many months of rent a new tenant pays as deposit (2 Jan 2027). Each house's DepositFee is always
    /// RentFee × DepositMonths (kept so by ShmsDbContext). 0 = no deposit: such a flat can't be a sitting flat.</summary>
    public int DepositMonths { get; set; } = 1;
    public bool RewardEnabled { get; set; } = false;
    public decimal? ManagementFeePercentage { get; set; }  // % of collected rent retained by Management; null = not set
    public Guid LandlordId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }

    public Landlord? Landlord { get; set; }
    public ICollection<House> Houses { get; set; } = new List<House>();
    public ICollection<AgentFlat> AgentFlats { get; set; } = new List<AgentFlat>();
}
