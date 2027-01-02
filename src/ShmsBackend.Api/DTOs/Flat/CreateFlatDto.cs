using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using ShmsBackend.Api.Helpers;

namespace ShmsBackend.Api.Models.DTOs.Flat;

public class HouseGroupDto
{
    [Required]
    public Guid HouseTypeId { get; set; }

    [Required]
    [Range(1, 200)]
    public int Count { get; set; }

    [Required]
    public string HouseNumberPrefix { get; set; } = string.Empty;

    [Required]
    [Range(1, double.MaxValue)]
    [WholeShillings] public decimal RentFee { get; set; }

    /// <summary>Ignored: the deposit is always rent × the flat's deposit months (set by the server).</summary>
    [WholeShillings(AllowZero = true)] public decimal DepositFee { get; set; }

    public bool ExistingTenant { get; set; } = false;
}

public class CreateFlatDto
{
    [Required]
    public string FlatName { get; set; } = string.Empty;

    public string? County { get; set; }
    public string? Constituency { get; set; }
    public string? Ward { get; set; }
    public string? GoogleMapsLink { get; set; }

    [Required]
    public Guid LandlordId { get; set; }

    public Guid? AgentId { get; set; }

    public int RentDueDay { get; set; } = 5;
    /// <summary>Months a new tenant cannot be billed for complaints. Blank or 0 = no grace period (the default).</summary>
    public int? BillableGracePeriodMonths { get; set; }
    public int VacateNoticeDeadlineDay { get; set; } = 15;
    public bool SitDeposit { get; set; } = false;
    /// <summary>Months of rent paid as deposit; blank = 1. 0 = no deposit (no sitting).</summary>
    public int? DepositMonths { get; set; }
    public bool RewardEnabled { get; set; } = false;
    public decimal? ManagementFeePercentage { get; set; }

    public List<HouseGroupDto> Houses { get; set; } = new();
}
