namespace ShmsBackend.Data.Models.Entities.Portal;

public class VacateApprovalAction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VacateRequestId { get; set; }
    public VacateRequest? VacateRequest { get; set; }
    public int AttemptNumber { get; set; }
    // Which decision this is (2 Jan 2027): "Notice" (the moving-out notice), "MonthChange" (a later/earlier month) or
    // "Inspection" (the damages, the original use; every older row is one).
    public string Stage { get; set; } = "Inspection";
    public int StepOrder { get; set; }
    public Guid ApproverId { get; set; }
    public string Decision { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime ActionedAt { get; set; } = DateTime.UtcNow;
}
