using System;
using System.ComponentModel.DataAnnotations;
using ShmsBackend.Api.Helpers;

namespace ShmsBackend.Api.Models.DTOs.House;

public class CreateHouseDto
{
    [Required]
    public string HouseNumber { get; set; } = string.Empty;

    [Required]
    public Guid HouseTypeId { get; set; }

    [Required]
    [Range(1, double.MaxValue)]
    [WholeShillings] public decimal RentFee { get; set; }

    /// <summary>Ignored: the deposit is always rent × the flat's deposit months (set by the server).</summary>
    [WholeShillings(AllowZero = true)] public decimal DepositFee { get; set; }

    [Required]
    public Guid FlatId { get; set; }

    public string? Description { get; set; }
    public string? Amenities { get; set; }
}
