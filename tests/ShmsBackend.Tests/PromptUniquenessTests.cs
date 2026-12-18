using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// F4 (M-Pesa fraud review): the database itself refuses a second attempt for the same M-Pesa prompt, and a second use of
/// the same receipt on complaint and vacate attempts. (Rent receipts repeat by design: one payment spread over several months.)
/// </summary>
public class PromptUniquenessTests
{
    private static IEntityType Entity<T>()
    {
        using var db = new ShmsDbContext(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return db.Model.FindEntityType(typeof(T))!;
    }

    private static IIndex? UniqueOn(IEntityType e, string property)
        => e.GetIndexes().SingleOrDefault(i => i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == property);

    [Theory]
    [InlineData(typeof(PaymentCheckoutAttempt))]
    [InlineData(typeof(ComplaintCheckoutAttempt))]
    [InlineData(typeof(VacateCheckoutAttempt))]
    public void Each_prompt_has_one_attempt(Type attempt)
    {
        using var db = new ShmsDbContext(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var e = db.Model.FindEntityType(attempt)!;
        UniqueOn(e, "CheckoutRequestId").Should().NotBeNull();
    }

    [Fact]
    public void A_receipt_is_used_once_on_complaint_and_vacate_attempts()
    {
        foreach (var e in new[] { Entity<ComplaintCheckoutAttempt>(), Entity<VacateCheckoutAttempt>() })
        {
            var ix = UniqueOn(e, "MpesaReceiptNumber");
            ix.Should().NotBeNull(e.ClrType.Name);
            ix!.GetFilter().Should().Contain("IS NOT NULL").And.Contain("<> ''", "attempts still waiting for their receipt have none");
        }
    }
}
