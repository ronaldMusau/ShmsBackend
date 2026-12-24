using ShmsBackend.Api.Helpers;
namespace ShmsBackend.Api.Models.DTOs.House;

public class UpdateHouseDto
{
    public string? HouseNumber { get; set; }
    public Guid? HouseTypeId { get; set; }
    [WholeShillings] public decimal? RentFee { get; set; }
    [WholeShillings(AllowZero = true)] public decimal? DepositFee { get; set; }
    public string? OccupancyStatus { get; set; }
    public string? PaymentStatus { get; set; }
    public string? Description { get; set; }
    public string? Amenities { get; set; }
}
