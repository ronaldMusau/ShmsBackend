using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Models.DTOs.House;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Portal;

public class HouseService
{
    private readonly ShmsDbContext _context;
    private readonly INotificationService _notificationService;
    private readonly ICacheHelper _cacheHelper;
    private readonly ILogger<HouseService> _logger;

    public HouseService(ShmsDbContext context, INotificationService notificationService, ICacheHelper cacheHelper, ILogger<HouseService> logger)
    {
        _context = context;
        _notificationService = notificationService;
        _cacheHelper = cacheHelper;
        _logger = logger;
    }

    public async Task<object> CreateAsync(CreateHouseDto dto)
    {
        var houseTypeExists = await _context.HouseTypes.AnyAsync(t => t.Id == dto.HouseTypeId && t.IsActive);
        if (!houseTypeExists)
            throw new InvalidOperationException("Invalid house type.");

        var flat = await _context.Flats.FindAsync(dto.FlatId);
        if (flat == null)
            throw new InvalidOperationException("Flat not found.");

        var duplicate = await _context.Houses
            .AnyAsync(h => h.FlatId == dto.FlatId && h.HouseTypeId == dto.HouseTypeId && h.HouseNumber == dto.HouseNumber && !h.IsDeleted);
        if (duplicate)
            throw new InvalidOperationException($"House number '{dto.HouseNumber}' already exists in this flat.");

        // One house type in a flat has one rent and one deposit (no per-house prices or discounts).
        var group = await GroupPriceAsync(dto.FlatId, dto.HouseTypeId, null);
        if (group.Mixed)
            throw new InvalidOperationException("Houses of this type on this flat do not all have the same rent and deposit, so a house cannot be added here until that is sorted out.");
        if (group.Rent != null && (dto.RentFee != group.Rent || dto.DepositFee != group.Deposit))
            throw new InvalidOperationException($"Houses of this type on this flat are KES {group.Rent:N2} rent and KES {group.Deposit:N2} deposit. A new house of the same type must have the same rent and deposit.");

        var house = new House
        {
            Id = Guid.NewGuid(),
            HouseNumber = dto.HouseNumber,
            HouseTypeId = dto.HouseTypeId,
            RentFee = dto.RentFee,
            DepositFee = dto.DepositFee,
            Description = dto.Description,
            Amenities = dto.Amenities,
            OccupancyStatus = OccupancyStatus.Vacant,
            PaymentStatus = PaymentStatus.NotPaid,
            FlatId = dto.FlatId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Houses.Add(house);
        await _context.SaveChangesAsync();

        try
        {
            var flatName = flat.FlatName;
            await _notificationService.SendToRolesAsync(
                new[]
                {
                    NotificationAudience.SuperAdmin,
                    NotificationAudience.Admin,
                    NotificationAudience.Secretary,
                    NotificationAudience.Manager,
                    NotificationAudience.Accountant
                },
                $"House {house.HouseNumber} added to {flatName}.",
                "property"
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send notification for house creation {HouseNumber}", house.HouseNumber);
        }

        try
        {
            await _notificationService.SendToUserAsync(
                flat.LandlordId.ToString(),
                $"A new house ({house.HouseNumber}) has been added to your flat '{flat.FlatName}'.",
                "property");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send house creation notification to landlord");
        }

        return (await GetByIdAsync(house.Id))!;
    }

    private IQueryable<ShmsBackend.Data.Models.Entities.Portal.House> BuildFilteredHouses(string? search, Guid? flatId, string? status)
    {
        var query = _context.Houses.AsQueryable();
        if (flatId.HasValue) query = query.Where(h => h.FlatId == flatId.Value);
        if (!string.IsNullOrWhiteSpace(status) &&
            Enum.TryParse<ShmsBackend.Data.Models.Entities.Portal.OccupancyStatus>(status, true, out var occ))
            query = query.Where(h => h.OccupancyStatus == occ);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(h =>
                EF.Functions.Like(h.HouseNumber, $"%{term}%") ||
                (h.Flat != null && EF.Functions.Like(h.Flat.FlatName, $"%{term}%")) ||
                (h.HouseTypeRef != null && EF.Functions.Like(h.HouseTypeRef.Name, $"%{term}%")) ||
                (h.Flat != null && h.Flat.Landlord != null &&
                    EF.Functions.Like(h.Flat.Landlord.FirstName + " " + h.Flat.Landlord.LastName, $"%{term}%")) ||
                _context.TenantHouseHistories.Any(t => t.HouseId == h.Id && t.RemovedAt == null &&
                    EF.Functions.Like(t.TenantFirstName + " " + t.TenantLastName, $"%{term}%")));
        }
        return query;
    }

    public async Task<IEnumerable<object>> GetAllAsync(string? search = null, Guid? flatId = null, string? status = null)
    {
        var query = BuildFilteredHouses(search, flatId, status);
        return await ProjectHouses(query.OrderBy(h => h.Flat!.FlatName).ThenBy(h => h.HouseNumber));
    }

    private async Task<IEnumerable<object>> ProjectHouses(IQueryable<ShmsBackend.Data.Models.Entities.Portal.House> ordered)
    {
        return await ordered
            .Select(h => new
            {
                h.Id,
                h.HouseNumber,
                HouseTypeName = h.HouseTypeRef != null ? h.HouseTypeRef.Name : null,
                h.RentFee,
                h.DepositFee,
                h.Description,
                h.Amenities,
                OccupancyStatus = h.OccupancyStatus.ToString(),
                PaymentStatus = h.PaymentStatus.ToString(),
                h.FlatId,
                Flat = h.Flat == null ? null : new { h.Flat.Id, h.Flat.FlatName },
                h.IsAwaitingExistingTenant,
                h.CreatedAt,
                h.UpdatedAt,
                LandlordName = h.Flat != null && h.Flat.Landlord != null
                    ? h.Flat.Landlord.FirstName + " " + h.Flat.Landlord.LastName : null,
                TenantName = _context.TenantHouseHistories
                    .Where(t => t.HouseId == h.Id && t.RemovedAt == null)
                    .OrderByDescending(t => t.AssignedAt)
                    .Select(t => t.TenantFirstName + " " + t.TenantLastName)
                    .FirstOrDefault(),
                ImagePaths = _context.HouseTypeImages
                    .Where(hti => hti.FlatId == h.FlatId && hti.HouseTypeId == h.HouseTypeId)
                    .OrderBy(hti => hti.SortOrder)
                    .Select(hti => hti.ImagePath)
                    .ToList()
            })
                        .ToListAsync<object>();
    }

    /// <summary>One page of houses, paged in the database: count + Skip/Take run in SQL, and the heavy
    /// projection (tenant name, images) is only computed for the rows on the page.</summary>
    public async Task<(IEnumerable<object> Items, int Total)> GetPagedAsync(string? search, Guid? flatId, string? status, int page, int pageSize)
    {
        var query = BuildFilteredHouses(search, flatId, status);
        var total = await query.CountAsync();
        var items = await ProjectHouses(query
            .OrderBy(h => h.Flat!.FlatName).ThenBy(h => h.HouseNumber)
            .Skip((page - 1) * pageSize).Take(pageSize));
        return (items, total);
    }

    public async Task<object?> GetByIdAsync(Guid id)
    {
        var house = await _context.Houses
            .Include(h => h.Flat)
            .Include(h => h.HouseTypeRef)
            .FirstOrDefaultAsync(h => h.Id == id);

        if (house == null) return null;

        var imagePaths = await _context.HouseTypeImages
            .Where(hti => hti.FlatId == house.FlatId && hti.HouseTypeId == house.HouseTypeId)
            .OrderBy(hti => hti.SortOrder)
            .Select(hti => hti.ImagePath)
            .ToListAsync();

        return MapToDto(house, imagePaths);
    }

    public async Task<IEnumerable<object>> GetByFlatAsync(Guid flatId)
    {
        return await _context.Houses
            .Where(h => h.FlatId == flatId)
            .Include(h => h.HouseTypeRef)
            .Select(h => new
            {
                h.Id,
                h.HouseNumber,
                HouseTypeName = h.HouseTypeRef != null ? h.HouseTypeRef.Name : null,
                h.RentFee,
                h.DepositFee,
                h.Description,
                h.Amenities,
                OccupancyStatus = h.OccupancyStatus.ToString(),
                PaymentStatus = h.PaymentStatus.ToString(),
                h.FlatId,
                h.IsAwaitingExistingTenant,
                h.CreatedAt,
                h.UpdatedAt,
                ImagePaths = _context.HouseTypeImages
                    .Where(hti => hti.FlatId == h.FlatId && hti.HouseTypeId == h.HouseTypeId)
                    .OrderBy(hti => hti.SortOrder)
                    .Select(hti => hti.ImagePath)
                    .ToList()
            })
            .ToListAsync<object>();
    }

    /// <summary>The one rent and deposit of a house type on a flat: null when it has no houses yet; Mixed when they differ.</summary>
    private async Task<(decimal? Rent, decimal? Deposit, bool Mixed)> GroupPriceAsync(Guid flatId, Guid houseTypeId, Guid? exceptHouseId)
    {
        var prices = await _context.Houses
            .Where(h => h.FlatId == flatId && h.HouseTypeId == houseTypeId && !h.IsDeleted && h.Id != exceptHouseId)
            .Select(h => new { h.RentFee, h.DepositFee })
            .Distinct()
            .ToListAsync();
        if (prices.Count == 0) return (null, null, false);
        if (prices.Count > 1) return (null, null, true);
        return (prices[0].RentFee, prices[0].DepositFee, false);
    }

    public async Task<object?> UpdateAsync(Guid id, UpdateHouseDto dto)
    {
        var house = await _context.Houses
            .Include(h => h.Flat)
            .FirstOrDefaultAsync(h => h.Id == id);
        if (house == null) return null;

        if (dto.HouseNumber != null)
        {
            var effectiveHouseTypeId = dto.HouseTypeId ?? house.HouseTypeId;
            var duplicate = await _context.Houses
                .AnyAsync(h => h.FlatId == house.FlatId && h.HouseTypeId == effectiveHouseTypeId && h.HouseNumber == dto.HouseNumber && h.Id != id && !h.IsDeleted);
            if (duplicate)
                throw new InvalidOperationException($"House number '{dto.HouseNumber}' already exists in this flat.");
            house.HouseNumber = dto.HouseNumber;
        }

        // Rent and deposit belong to the house type on the flat (Edit Flat), never to one house.
        if ((dto.RentFee.HasValue && dto.RentFee.Value != house.RentFee) || (dto.DepositFee.HasValue && dto.DepositFee.Value != house.DepositFee))
            throw new InvalidOperationException("Rent and deposit are set for the whole house type on Edit Flat, not for one house.");

        if (dto.HouseTypeId.HasValue)
        {
            var houseTypeExists = await _context.HouseTypes.AnyAsync(t => t.Id == dto.HouseTypeId.Value && t.IsActive);
            if (!houseTypeExists)
                throw new InvalidOperationException("Invalid house type.");
            if (dto.HouseTypeId.Value != house.HouseTypeId)
            {
                // Moving a house into another type must not give that type two prices.
                var target = await GroupPriceAsync(house.FlatId, dto.HouseTypeId.Value, house.Id);
                if (target.Mixed || (target.Rent != null && (target.Rent != house.RentFee || target.Deposit != house.DepositFee)))
                    throw new InvalidOperationException("Houses of that type on this flat have a different rent or deposit, so this house cannot be moved into it.");
            }
            house.HouseTypeId = dto.HouseTypeId.Value;
        }
        if (dto.Description != null) house.Description = dto.Description;
        if (dto.Amenities != null) house.Amenities = dto.Amenities;

        if (dto.OccupancyStatus != null)
        {
            if (!Enum.TryParse<OccupancyStatus>(dto.OccupancyStatus, true, out var occupancyStatus))
                throw new InvalidOperationException($"Invalid occupancy status: {dto.OccupancyStatus}");
            house.OccupancyStatus = occupancyStatus;
        }

        if (dto.PaymentStatus != null)
        {
            if (!Enum.TryParse<PaymentStatus>(dto.PaymentStatus, true, out var paymentStatus))
                throw new InvalidOperationException($"Invalid payment status: {dto.PaymentStatus}");
            house.PaymentStatus = paymentStatus;
        }

        house.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        await _cacheHelper.InvalidatePublicListingsCacheAsync();

        try
        {
            if (dto.OccupancyStatus != null)
            {
                var flatName = house.Flat?.FlatName ?? "a flat";
                await _notificationService.SendToRolesAsync(
                    new[]
                    {
                        NotificationAudience.SuperAdmin,
                        NotificationAudience.Admin,
                        NotificationAudience.Secretary,
                        NotificationAudience.Accountant
                    },
                    $"House {house.HouseNumber} at {flatName} is now {house.OccupancyStatus}.",
                    "property"
                );
            }

            if (dto.PaymentStatus != null)
            {
                var flatName = house.Flat?.FlatName ?? "a flat";
                await _notificationService.SendToRolesAsync(
                    new[]
                    {
                        NotificationAudience.SuperAdmin,
                        NotificationAudience.Admin,
                        NotificationAudience.Accountant
                    },
                    $"Payment status for House {house.HouseNumber} at {flatName} updated to {house.PaymentStatus}.",
                    "payment"
                );
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send notification for house update {HouseNumber}", house.HouseNumber);
        }

        return await GetByIdAsync(id);
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        var house = await _context.Houses.FindAsync(id);
        if (house == null) return false;

        house.IsDeleted = true;
        house.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        await _cacheHelper.InvalidatePublicListingsCacheAsync();
        return true;
    }

    public async Task<IEnumerable<object>> GetHistoryAsync(Guid houseId)
    {
        return await _context.TenantHouseHistories
            .Where(h => h.HouseId == houseId)
            .OrderByDescending(h => h.AssignedAt)
            .Select(h => (object)new
            {
                h.Id,
                h.TenantId,
                h.TenantFirstName,
                h.TenantLastName,
                h.TenantEmail,
                h.TenantPhone,
                h.HouseNumber,
                h.FlatName,
                h.AssignedAt,
                h.RemovedAt
            })
            .ToListAsync();
    }

    private static object MapToDto(House h, List<string> imagePaths) => new
    {
        h.Id,
        h.HouseNumber,
        HouseTypeName = h.HouseTypeRef != null ? h.HouseTypeRef.Name : null,
        h.RentFee,
        h.DepositFee,
        h.Description,
        h.Amenities,
        OccupancyStatus = h.OccupancyStatus.ToString(),
        PaymentStatus = h.PaymentStatus.ToString(),
        h.FlatId,
        Flat = h.Flat == null ? null : new { h.Flat.Id, h.Flat.FlatName },
        h.IsAwaitingExistingTenant,
        h.CreatedAt,
        h.UpdatedAt,
        ImagePaths = imagePaths
    };
}
