using System;
using System.ComponentModel.DataAnnotations;
using ShmsBackend.Api.Validation;
using ShmsBackend.Api.Helpers;

namespace ShmsBackend.Api.Models.DTOs.Tenant;

public class CreateTenantDto
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MinLength(8)]
    public string Password { get; set; } = string.Empty;

    [Required]
    public string FirstName { get; set; } = string.Empty;

    [Required]
    public string LastName { get; set; } = string.Empty;

    [Phone]
    public string? PhoneNumber { get; set; }

    public string? NationalId { get; set; }

    [MinimumAge(18)]
    public DateTime? DateOfBirth { get; set; }

    public string? EmergencyContactName { get; set; }

    public string? EmergencyContactPhone { get; set; }

    public Guid? HouseId { get; set; }
    public int? LeaseStartMonth { get; set; }
    public int? LeaseStartYear { get; set; }
    public bool? DepositAlreadySitting { get; set; }
    [WholeShillings(AllowZero = true)] public decimal? ExternalDepositAmount { get; set; }

    // Optional — set only when this registration converts a specific ExplorerInterest (Stage 2's
    // Explorer-conversion path). Stays null for ordinary manual registration.
    public Guid? SourceExplorerInterestId { get; set; }
}
