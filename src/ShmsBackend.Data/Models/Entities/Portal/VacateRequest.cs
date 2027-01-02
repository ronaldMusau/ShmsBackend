using ShmsBackend.Data.Models.Interfaces;

namespace ShmsBackend.Data.Models.Entities.Portal;

public class VacateRequest : ISoftDelete
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public int TenancyCycle { get; set; } // the tenant's TenancyCycle at the moment this request was raised — scopes tenant self-service views to the current tenancy
    public Guid HouseId { get; set; }
    public Guid FlatId { get; set; }
    public Guid LandlordId { get; set; }
    public string Status { get; set; } = "Open";
    public bool NeedsResubmission { get; set; } = false;
    public int? CurrentApprovalStepOrder { get; set; }
    public int ApprovalAttemptNumber { get; set; } = 1;
    public int VacateMonth { get; set; }
    public int VacateYear { get; set; }
    public bool SitDeposit { get; set; }
    // Moving-out rebuild (2 Jan 2027). A sitting tenant's deposit covers the last N months up to and including the
    // moving-out month; N is the deposit months the tenant actually paid, fixed when the notice is given.
    public int DepositMonthsCovered { get; set; }
    // The notice itself is approved first (same Vacate approvers), before any inspection. From then on the house can
    // be listed, a new tenant can pre-register, and nobody can pay past the moving-out month.
    public DateTime? NoticeApprovedAt { get; set; }
    // What the paid-ahead money was when the tenant (or staff for them) accepted the forfeit warning.
    public decimal? ForfeitAcceptedAmount { get; set; }
    public DateTime? ForfeitAcceptedAt { get; set; }
    // A change of the moving-out month (later or earlier) waiting for approval; the current month stays in force until
    // it is approved. ChangeApprovalStepOrder is the approval step it is waiting on.
    public int? ProposedVacateMonth { get; set; }
    public int? ProposedVacateYear { get; set; }
    public DateTime? ProposedChangeAt { get; set; }
    public Guid? ProposedChangeById { get; set; }
    public string? ProposedChangeByRole { get; set; }
    public string? ProposedChangeReason { get; set; }
    public decimal? ProposedForfeitAcceptedAmount { get; set; }
    public int? ChangeApprovalStepOrder { get; set; }
    public Guid? AssignedAgentId { get; set; }
    public DateTime? InspectionAssignedAt { get; set; }
    public DateTime? InspectionSubmittedAt { get; set; }
    public string? FinalRemarks { get; set; }
    public DateTime? FinalRemarksAt { get; set; }
    public Guid? FinalRemarksByAdminId { get; set; }
    public DateTime? ClosedAt { get; set; }
    public Guid? ClosedByAdminId { get; set; }
    public DateTime? SettledAt { get; set; }
    public Guid? ReviewedByAdminId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime? LastReminderSentAt { get; set; }
    // Moving-out month reminders (step 3, 2 Jan 2027), each sent once: on the 1st of the moving-out month, and
    // 14 days before it ends while the inspection isn't submitted. To the agent, Admin and Secretary.
    public DateTime? MonthStartReminderAt { get; set; }
    public DateTime? MonthEndReminderAt { get; set; }
    public string? Reason { get; set; }
    public string InitiationType { get; set; } = "Voluntary"; // "Voluntary" or "Delinquency"
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }
    public ICollection<VacateInspectionLine> InspectionLines { get; set; } = new List<VacateInspectionLine>();
    public ICollection<VacateApprovalAction> ApprovalActions { get; set; } = new List<VacateApprovalAction>();
    public ICollection<VacateAppeal> Appeals { get; set; } = new List<VacateAppeal>();
    public ICollection<VacateMessage> Messages { get; set; } = new List<VacateMessage>();
}
