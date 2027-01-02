using System.ComponentModel.DataAnnotations;
using ShmsBackend.Api.Helpers;

namespace ShmsBackend.Api.Models.DTOs.Flat;

public class IncreaseHouseCountDto
{
    [Required]
    [Range(1, 200)]
    public int AdditionalCount { get; set; }
}

public class EditHouseGroupDto
{
    [Required]
    public string NewPrefix { get; set; } = string.Empty;

    [Required]
    [Range(1, double.MaxValue)]
    [WholeShillings] public decimal NewRentFee { get; set; }

    /// <summary>Ignored: the deposit is always rent × the flat's deposit months (set by the server).</summary>
    [WholeShillings(AllowZero = true)] public decimal NewDepositFee { get; set; }

    [Required]
    [Range(1, 200)]
    public int NewCount { get; set; }
}
