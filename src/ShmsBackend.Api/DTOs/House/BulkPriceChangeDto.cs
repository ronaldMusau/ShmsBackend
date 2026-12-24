using System;
using System.Collections.Generic;
using ShmsBackend.Api.Helpers;

namespace ShmsBackend.Api.Models.DTOs.House;

public class BulkPriceChangeDto
{
    public List<Guid> HouseIds { get; set; } = new();
    [WholeShillings] public decimal NewRentFee { get; set; }
    [WholeShillings(AllowZero = true)] public decimal NewDepositFee { get; set; }
    public int? EffectiveMonth { get; set; }
    public int? EffectiveYear { get; set; }
}
