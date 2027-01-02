using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Interfaces;

namespace ShmsBackend.Data.Context;

public class ShmsDbContext : DbContext
{
    public ShmsDbContext(DbContextOptions<ShmsDbContext> options) : base(options)
    {
    }

    // Admin hierarchy (Table-per-Type)
    public DbSet<Admin> Admins { get; set; }
    public DbSet<SuperAdmin> SuperAdmins { get; set; }
    public DbSet<AdminUser> AdminUsers { get; set; }
    public DbSet<Manager> Managers { get; set; }
    public DbSet<Accountant> Accountants { get; set; }
    public DbSet<Secretary> Secretaries { get; set; }

    // Portal user hierarchy (Table-per-Type)
    public DbSet<PortalUser> PortalUsers { get; set; }
    public DbSet<Landlord> Landlords { get; set; }
    public DbSet<Agent> Agents { get; set; }
    public DbSet<Tenant> Tenants { get; set; }
    public DbSet<Explorer> Explorers { get; set; }

    // Property listings
    public DbSet<House> Houses { get; set; }
    public DbSet<HouseType> HouseTypes { get; set; }
    public DbSet<Flat> Flats { get; set; }
    public DbSet<HouseImage> HouseImages { get; set; }
    public DbSet<HouseTypeImage> HouseTypeImages { get; set; }
    public DbSet<PendingRentChange> PendingRentChanges { get; set; }
    public DbSet<FlatEditRequest> FlatEditRequests { get; set; }
    public DbSet<FlatEditApprovalAction> FlatEditApprovalActions { get; set; }
    public DbSet<FlatEditLandlordDecision> FlatEditLandlordDecisions { get; set; }
    public DbSet<FlatEditHouseTypeChange> FlatEditHouseTypeChanges { get; set; }

    // Agent–Flat assignments
    public DbSet<AgentFlat> AgentFlats { get; set; }

    // House listing engagement
    public DbSet<HouseListingLike> HouseListingLikes { get; set; }
    public DbSet<HouseListingRating> HouseListingRatings { get; set; }
    public DbSet<HouseListingComment> HouseListingComments { get; set; }
    public DbSet<HouseListingBookmark> HouseListingBookmarks { get; set; }

    // Notifications
    public DbSet<Notification> Notifications { get; set; }
    public DbSet<SecurityEvent> SecurityEvents { get; set; }
    public DbSet<SecuritySettings> SecuritySettings { get; set; }
    public DbSet<ReconciliationReview> ReconciliationReviews { get; set; }
    public DbSet<MpesaCallbackLog> MpesaCallbackLogs { get; set; }
    public DbSet<B2CPayout> B2CPayouts { get; set; }
    public DbSet<ReversalRequest> ReversalRequests { get; set; }
    public DbSet<MoneyApprovalAction> MoneyApprovalActions { get; set; }
    public DbSet<BlockedIp> BlockedIps { get; set; }
    public DbSet<LoginActivity> LoginActivities { get; set; }
    public DbSet<LoginChallenge> LoginChallenges { get; set; }
    public DbSet<UserSession> UserSessions { get; set; }
    public DbSet<PasswordResetLink> PasswordResetLinks { get; set; }
    public DbSet<AdminRecoveryCode> AdminRecoveryCodes { get; set; }
    public DbSet<NotificationPreference> NotificationPreferences { get; set; }
    public DbSet<PushSubscription> PushSubscriptions { get; set; }

    // Terms & Conditions
    public DbSet<TermsAndConditions> TermsAndConditions { get; set; }
    public DbSet<TermsAcceptance> TermsAcceptances { get; set; }
    public DbSet<TermsHistory> TermsHistories { get; set; }

    // Tenant house history
    public DbSet<TenantHouseHistory> TenantHouseHistories { get; set; }

    // Payments
    public DbSet<Payment> Payments { get; set; }
    public DbSet<PaymentApplication> PaymentApplications { get; set; }
    public DbSet<PaymentCheckoutAttempt> PaymentCheckoutAttempts { get; set; }
    public DbSet<ServiceChargeSetting> ServiceChargeSettings { get; set; }

    // Rewards
    public DbSet<RewardSettings> RewardSettings { get; set; }
    public DbSet<RewardTransaction> RewardTransactions { get; set; }

    // Company Settings
    public DbSet<CompanySettings> CompanySettings { get; set; }

    // Complaints
    public DbSet<ComplaintType> ComplaintTypes { get; set; }
    public DbSet<ApprovalSequenceStep> ApprovalSequenceSteps { get; set; }
    public DbSet<Complaint> Complaints { get; set; }
    public DbSet<ComplaintAttachment> ComplaintAttachments { get; set; }
    public DbSet<ComplaintApprovalAction> ComplaintApprovalActions { get; set; }
    public DbSet<ComplaintStatusHistoryEntry> ComplaintStatusHistory { get; set; }
    public DbSet<ComplaintMessage> ComplaintMessages { get; set; }
    public DbSet<ComplaintWorkAttempt> ComplaintWorkAttempts { get; set; }
    public DbSet<ComplaintCheckoutAttempt> ComplaintCheckoutAttempts { get; set; }
    public DbSet<ComplaintInspection> ComplaintInspections { get; set; }
    public DbSet<ComplaintLandlordDecision> ComplaintLandlordDecisions { get; set; }
    public DbSet<Deduction> Deductions { get; set; }
    public DbSet<Expense> Expenses { get; set; }

    // Viewing Sessions
    public DbSet<ListingViewingSession> ListingViewingSessions { get; set; }
    public DbSet<SessionMessage> SessionMessages { get; set; }
    public DbSet<ExplorerInterest> ExplorerInterests { get; set; }

    // Tenant warnings (delinquency escalation)
    public DbSet<TenantWarning> TenantWarnings { get; set; }

    // Vacate
    public DbSet<VacateRequest> VacateRequests { get; set; }
    public DbSet<VacateInspectionLine> VacateInspectionLines { get; set; }
    public DbSet<VacateInspectionLineAttachment> VacateInspectionLineAttachments { get; set; }
    public DbSet<VacateApprovalAction> VacateApprovalActions { get; set; }
    public DbSet<VacateAppeal> VacateAppeals { get; set; }
    public DbSet<VacateAppealLine> VacateAppealLines { get; set; }
    public DbSet<VacateSettlement> VacateSettlements { get; set; }
    public DbSet<VacateForfeitedAdvance> VacateForfeitedAdvances { get; set; }
    public DbSet<VacateCheckoutAttempt> VacateCheckoutAttempts { get; set; }
    public DbSet<VacateMessage> VacateMessages { get; set; }

    // Weekly shared password
    public DbSet<WeeklyDefaultPassword> WeeklyDefaultPasswords { get; set; }
    public DbSet<WeeklyPasswordSubscriber> WeeklyPasswordSubscribers { get; set; }

    // Weekly client-portal support password
    public DbSet<WeeklyClientPassword> WeeklyClientPasswords { get; set; }
    public DbSet<WeeklyClientPasswordSubscriber> WeeklyClientPasswordSubscribers { get; set; }

    // Agreement documents + ID documents
    public DbSet<AgreementTemplate> AgreementTemplates { get; set; }
    public DbSet<AgreementTemplateHistory> AgreementTemplateHistories { get; set; }
    public DbSet<UserAgreement> UserAgreements { get; set; }
    public DbSet<UserIdDocument> UserIdDocuments { get; set; }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ApplyDepositRule();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ApplyDepositRule();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Deposit = rent × the flat's deposit months (Ronald, 2 Jan 2027), everywhere a house's price is written: creating a
    /// flat or house, editing a house type group, bulk and scheduled rent changes, and a change of the flat's deposit
    /// months. A deposit typed on a form is ignored. A tenant's own deposit is what their initial payment billed
    /// (Payment.DepositAmount), so a later change here only affects new tenants.
    /// </summary>
    private void ApplyDepositRule()
    {
        var monthsOf = new Dictionary<Guid, int>();
        foreach (var f in ChangeTracker.Entries<Flat>().Where(e => e.State is EntityState.Added or EntityState.Modified).ToList())
            monthsOf[f.Entity.Id] = f.Entity.DepositMonths;
        int Months(Guid flatId)
        {
            if (monthsOf.TryGetValue(flatId, out var m)) return m;
            m = Flats.IgnoreQueryFilters().Where(x => x.Id == flatId).Select(x => x.DepositMonths).FirstOrDefault();
            monthsOf[flatId] = m;
            return m;
        }

        // The flat's deposit months changed: every house on it, and every rent change not yet applied, follows.
        foreach (var f in ChangeTracker.Entries<Flat>()
                     .Where(e => e.State == EntityState.Modified && e.Property(x => x.DepositMonths).IsModified).ToList())
        {
            var flatId = f.Entity.Id;
            foreach (var h in Houses.IgnoreQueryFilters().Where(x => x.FlatId == flatId).ToList())
                h.DepositFee = h.RentFee * f.Entity.DepositMonths;
            foreach (var c in PendingRentChanges.Where(x => x.AppliedAt == null && x.House!.FlatId == flatId).ToList())
                c.NewDepositFee = c.NewRentFee * f.Entity.DepositMonths;
        }

        // Only where a price is being written: a house saved for another reason (occupancy, listing) keeps its figures.
        foreach (var h in ChangeTracker.Entries<House>().Where(e => e.State == EntityState.Added || (e.State == EntityState.Modified
                     && (e.Property(x => x.RentFee).IsModified || e.Property(x => x.DepositFee).IsModified || e.Property(x => x.FlatId).IsModified))).ToList())
        {
            var want = h.Entity.RentFee * Months(h.Entity.FlatId);
            if (h.Entity.DepositFee != want) h.Entity.DepositFee = want;
        }

        foreach (var c in ChangeTracker.Entries<PendingRentChange>().Where(e => e.State == EntityState.Added || (e.State == EntityState.Modified
                     && e.Entity.AppliedAt == null && (e.Property(x => x.NewRentFee).IsModified || e.Property(x => x.NewDepositFee).IsModified))).ToList())
        {
            var flatId = c.Entity.House?.FlatId
                ?? Houses.IgnoreQueryFilters().Where(x => x.Id == c.Entity.HouseId).Select(x => x.FlatId).FirstOrDefault();
            var want = c.Entity.NewRentFee * Months(flatId);
            if (c.Entity.NewDepositFee != want) c.Entity.NewDepositFee = want;
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // ── Admin Configuration ──────────────────────────────────────────────
        modelBuilder.Entity<Admin>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Email);
            entity.Property(e => e.Email).IsRequired().HasMaxLength(255);
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.Property(e => e.FirstName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.LastName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.PhoneNumber).HasMaxLength(20);
            entity.Property(e => e.DateOfBirth);
            entity.Property(e => e.NationalId).HasMaxLength(50);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.IsEmailVerified).HasDefaultValue(false);
            entity.Property(e => e.EmailVerificationToken).HasMaxLength(500);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UserType).IsRequired();
            entity.Property(e => e.CreatedBy).HasColumnName("CreatedBy");
            entity.HasOne(e => e.Creator)
                .WithMany()
                .HasForeignKey(e => e.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);
            entity.ToTable("Admins");
        });

        modelBuilder.Entity<SuperAdmin>(entity => entity.ToTable("SuperAdmins"));

        modelBuilder.Entity<AdminUser>(entity =>
        {
            entity.ToTable("AdminUsers");
            entity.Property(e => e.Department).HasMaxLength(100);
        });

        modelBuilder.Entity<Manager>(entity =>
        {
            entity.ToTable("Managers");
            entity.Property(e => e.ManagedDepartment).HasMaxLength(100);
        });

        modelBuilder.Entity<Accountant>(entity =>
        {
            entity.ToTable("Accountants");
            entity.Property(e => e.LicenseNumber).HasMaxLength(50);
        });

        modelBuilder.Entity<Secretary>(entity =>
        {
            entity.ToTable("Secretaries");
            entity.Property(e => e.OfficeNumber).HasMaxLength(20);
        });

        // ── PortalUser Configuration (Table-per-Type) ────────────────────────
        modelBuilder.Entity<PortalUser>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Email);
            entity.Property(e => e.Email).IsRequired().HasMaxLength(255);
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.Property(e => e.FirstName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.LastName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.PhoneNumber).HasMaxLength(20);
            entity.Property(e => e.DateOfBirth);
            entity.Property(e => e.NationalId).HasMaxLength(50);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.IsEmailVerified).HasDefaultValue(false);
            entity.Property(e => e.PendingEmail).HasMaxLength(255);
            entity.Property(e => e.EmailVerificationToken).HasMaxLength(500);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.PortalUserType).IsRequired();
            entity.ToTable("PortalUsers");
        });

        modelBuilder.Entity<Landlord>(entity =>
        {
            entity.ToTable("Landlords");
            entity.Property(e => e.AgencyName).HasMaxLength(200);
        });

        modelBuilder.Entity<Agent>(entity =>
        {
            entity.ToTable("Agents");
            entity.Property(e => e.AgencyName).HasMaxLength(200);
            entity.Property(e => e.LicenseNumber).HasMaxLength(50);
        });

        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.ToTable("Tenants");
            entity.Property(e => e.EmergencyContactName).HasMaxLength(100);
            entity.Property(e => e.EmergencyContactPhone).HasMaxLength(20);
            entity.Property(e => e.ExternalDepositAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.PointsBalance).HasColumnType("decimal(18,4)");
            entity.HasOne(e => e.House)
                  .WithMany(h => h.Tenants)
                  .HasForeignKey(e => e.HouseId)
                  .OnDelete(DeleteBehavior.SetNull)
                  .IsRequired(false);
        });

        modelBuilder.Entity<Explorer>(entity =>
        {
            entity.ToTable("Explorers");
        });

        // ── Flat Configuration ───────────────────────────────────────────────
        // Moving-out rebuild (2 Jan 2027): money columns on the notice, and which decision an approval row is.
        modelBuilder.Entity<VacateRequest>(entity =>
        {
            entity.Property(e => e.ForfeitAcceptedAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.ProposedForfeitAcceptedAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.ProposedChangeByRole).HasMaxLength(30);
            entity.Property(e => e.ProposedChangeReason).HasMaxLength(500);
        });
        modelBuilder.Entity<VacateApprovalAction>(entity =>
        {
            entity.Property(e => e.Stage).HasMaxLength(20).HasDefaultValue("Inspection");
        });

        modelBuilder.Entity<Flat>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FlatName).IsRequired().HasMaxLength(200);
            entity.HasIndex(e => e.FlatName).IsUnique();
            entity.Property(e => e.County).HasMaxLength(100);
            entity.Property(e => e.Constituency).HasMaxLength(100);
            entity.Property(e => e.Ward).HasMaxLength(100);
            entity.Property(e => e.ManagementFeePercentage).HasColumnType("decimal(18,4)");
            entity.Property(e => e.DepositMonths).HasDefaultValue(1);
            entity.HasOne(e => e.Landlord)
                  .WithMany()
                  .HasForeignKey(e => e.LandlordId)
                  .OnDelete(DeleteBehavior.Restrict);
            entity.HasMany(e => e.Houses)
                  .WithOne(h => h.Flat)
                  .HasForeignKey(h => h.FlatId)
                  .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.County, e.Constituency, e.Ward });
        });

        // ── HouseType Configuration ──────────────────────────────────────────
        modelBuilder.Entity<HouseType>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(150);
        });

        // ── House Configuration ──────────────────────────────────────────────
        modelBuilder.Entity<House>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.HouseNumber).IsRequired().HasMaxLength(20);
            entity.Property(e => e.RentFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.DepositFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.Description).HasMaxLength(2000);
            entity.Property(e => e.Amenities).HasMaxLength(500);
            entity.Property(e => e.OccupancyStatus)
                  .HasConversion<string>()
                  .HasDefaultValue(OccupancyStatus.Vacant);
            entity.Property(e => e.PaymentStatus)
                  .HasConversion<string>()
                  .HasDefaultValue(PaymentStatus.NotPaid)
                  .HasSentinel(PaymentStatus.NotPaid);
            entity.HasOne(h => h.HouseTypeRef)
                  .WithMany()
                  .HasForeignKey(h => h.HouseTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(h => new { h.FlatId, h.HouseTypeId, h.HouseNumber })
                  .IsUnique()
                  .HasFilter("[IsDeleted] = 0");
            entity.HasIndex(e => new { e.OccupancyStatus, e.IsListingHidden });
        });

        // ── HouseTypeImage Configuration ─────────────────────────────────────
        modelBuilder.Entity<HouseTypeImage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ImagePath).IsRequired().HasMaxLength(500);
            entity.HasOne<Flat>()
                  .WithMany()
                  .HasForeignKey(e => e.FlatId)
                  .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<HouseType>()
                  .WithMany()
                  .HasForeignKey(e => e.HouseTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // ── HouseImage Configuration ─────────────────────────────────────────
        modelBuilder.Entity<HouseImage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ImagePath).IsRequired().HasMaxLength(500);
            entity.HasOne(e => e.House)
                  .WithMany(h => h.Images)
                  .HasForeignKey(e => e.HouseId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PaymentApplication>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MpesaReceiptNumber).IsRequired().HasMaxLength(100);
            entity.Property(e => e.AmountApplied).HasColumnType("decimal(18,2)");
            entity.HasOne(e => e.Payment)
                  .WithMany(p => p.Applications)
                  .HasForeignKey(e => e.PaymentId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PaymentCheckoutAttempt>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CheckoutRequestId).IsRequired().HasMaxLength(100);
            // One attempt per M-Pesa prompt, enforced by the database (F4: a prompt can never be recorded twice).
            entity.HasIndex(e => e.CheckoutRequestId).IsUnique().HasDatabaseName("UQ_PaymentCheckoutAttempts_CheckoutRequestId");
            entity.Property(e => e.RequestedAmount).HasPrecision(18, 2);
            entity.Property(e => e.ServiceChargeAmount).HasPrecision(18, 2);
            entity.HasOne(e => e.Payment)
                  .WithMany()
                  .HasForeignKey(e => e.PaymentId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── PendingRentChange Configuration ─────────────────────────────────
        modelBuilder.Entity<PendingRentChange>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.NewRentFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.NewDepositFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.OldRentFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.OldDepositFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasOne(e => e.House)
                  .WithMany()
                  .HasForeignKey(e => e.HouseId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── FlatEditRequest Configuration ────────────────────────────────────
        modelBuilder.Entity<FlatEditRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(50);
            entity.Property(e => e.ProposedManagementFeePercentage).HasColumnType("decimal(18,4)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasOne(e => e.Flat)
                  .WithMany()
                  .HasForeignKey(e => e.FlatId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── FlatEditApprovalAction Configuration ────────────────────────────
        modelBuilder.Entity<FlatEditApprovalAction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.FlatEditRequest)
                  .WithMany()
                  .HasForeignKey(e => e.FlatEditRequestId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── FlatEditLandlordDecision Configuration ──────────────────────────
        modelBuilder.Entity<FlatEditLandlordDecision>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.FlatEditRequest)
                  .WithMany()
                  .HasForeignKey(e => e.FlatEditRequestId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── FlatEditHouseTypeChange Configuration ────────────────────────────
        modelBuilder.Entity<FlatEditHouseTypeChange>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ActionType).IsRequired().HasMaxLength(50);
            entity.Property(e => e.ProposedRentFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.ProposedDepositFee).HasColumnType("decimal(10,2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasOne(e => e.FlatEditRequest)
                  .WithMany(r => r.HouseTypeChanges)
                  .HasForeignKey(e => e.FlatEditRequestId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── AgentFlat Configuration ──────────────────────────────────────────
        modelBuilder.Entity<AgentFlat>(entity =>
        {
            entity.HasKey(e => new { e.AgentId, e.FlatId });
            entity.HasOne(e => e.Agent)
                  .WithMany(a => a.AgentFlats)
                  .HasForeignKey(e => e.AgentId)
                  .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Flat)
                  .WithMany(f => f.AgentFlats)
                  .HasForeignKey(e => e.FlatId)
                  .OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.AssignedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.ToTable("AgentFlats");
        });

        // ── Notification Configuration ───────────────────────────────────────
        modelBuilder.Entity<Notification>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Message).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Category).HasMaxLength(50).HasDefaultValue("general");
            entity.Property(e => e.TargetUserId).HasMaxLength(100);
            entity.Property(e => e.EntityType).HasMaxLength(50);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasIndex(e => e.TargetUserId);
            entity.HasIndex(e => e.Audience);
            entity.HasIndex(e => e.IsRead);
            entity.ToTable("Notifications");
        });

        // ── NotificationPreference Configuration ─────────────────────────────
        modelBuilder.Entity<NotificationPreference>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.IsPortalUser }).IsUnique();
            entity.Property(e => e.MasterEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.MasterInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.MasterPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.RentEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.RentInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.RentPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.ComplaintsEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.ComplaintsInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.ComplaintsPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.ApprovalsEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.ApprovalsInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.ApprovalsPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.PropertiesEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.PropertiesInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.PropertiesPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.AccountEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.AccountInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.AccountPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.TeamActivityEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.TeamActivityInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.TeamActivityPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.RewardsEmailEnabled).HasDefaultValue(true);
            entity.Property(e => e.RewardsInAppEnabled).HasDefaultValue(true);
            entity.Property(e => e.RewardsPushEnabled).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.ToTable("NotificationPreferences");
        });

        // ── PushSubscription Configuration ──────────────────────────────────
        // One row per signed-in device (sessions per device, 13 Dec 2026).
        modelBuilder.Entity<UserSession>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserKind).IsRequired().HasMaxLength(10);
            entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);
            entity.Property(e => e.PreviousTokenHash).HasMaxLength(64);
            entity.Property(e => e.DeviceId).HasMaxLength(64);
            entity.Property(e => e.DeviceName).HasMaxLength(120);
            entity.Property(e => e.IpAddress).HasMaxLength(45);
            entity.Property(e => e.RevokedReason).HasMaxLength(40);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => e.PreviousTokenHash);
            entity.HasIndex(e => new { e.UserId, e.UserKind, e.RevokedAt });
        });

        modelBuilder.Entity<PasswordResetLink>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(10);
            entity.Property(e => e.Scope).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Email).IsRequired().HasMaxLength(256);
            entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);
            entity.Property(e => e.UsedAt).IsConcurrencyToken();
            entity.Property(e => e.AccountIds).HasMaxLength(400);
            entity.Property(e => e.IpAddress).HasMaxLength(45);
            entity.Property(e => e.UserAgent).HasMaxLength(256);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => new { e.Email, e.Scope, e.Kind, e.CreatedAt });
        });

        modelBuilder.Entity<PushSubscription>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Endpoint).IsRequired();
            entity.Property(e => e.P256dh).IsRequired();
            entity.Property(e => e.Auth).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            // No unique constraint / index on UserId — a user may have many subscriptions
            // (one per device / browser).
            entity.ToTable("PushSubscriptions");
        });

        // ── TermsAndConditions Configuration ────────────────────────────────
        modelBuilder.Entity<TermsAndConditions>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Content).IsRequired();
            entity.Property(e => e.Version).HasDefaultValue(1);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasIndex(e => e.Role).IsUnique();
            entity.ToTable("TermsAndConditions");
        });

        // ── TermsAcceptance Configuration ───────────────────────────────────
        modelBuilder.Entity<TermsAcceptance>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.AcceptedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasIndex(e => new { e.PortalUserId, e.Role, e.Version });
            entity.ToTable("TermsAcceptances");
        });

        // ── TermsHistory Configuration ─────────────────────────────────────
        modelBuilder.Entity<TermsHistory>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Content).IsRequired();
            entity.Property(e => e.ArchivedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasIndex(e => new { e.Role, e.Version });
            entity.ToTable("TermsHistories");
        });

        // ── TenantHouseHistory Configuration ────────────────────────────────
        modelBuilder.Entity<TenantHouseHistory>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.House)
                .WithMany()
                .HasForeignKey(e => e.HouseId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.TenantFirstName).HasMaxLength(100);
            entity.Property(e => e.TenantLastName).HasMaxLength(100);
            entity.Property(e => e.TenantEmail).HasMaxLength(255);
            entity.Property(e => e.TenantPhone).HasMaxLength(20);
            entity.Property(e => e.HouseNumber).HasMaxLength(50);
            entity.Property(e => e.FlatName).HasMaxLength(200);
        });

        // ── Payment Configuration ────────────────────────────────────────────
        modelBuilder.Entity<Payment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.AmountPaid).HasColumnType("decimal(18,2)");
            entity.Property(e => e.Balance).HasColumnType("decimal(18,2)");
            entity.Property(e => e.RentAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.DepositAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.ServiceChargeAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.CreditApplied).HasColumnType("decimal(18,2)");
            entity.Property(e => e.PointsApplied).HasColumnType("decimal(18,2)");
            entity.Property(e => e.RequestedDistributionAmount).HasColumnType("decimal(18,2)");
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.House).WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Flat).WithMany().HasForeignKey(e => e.FlatId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.Month, e.Year });
            entity.HasIndex(e => new { e.IsDeleted, e.PaymentStatus });
        });

        // ── ServiceChargeSetting Configuration ──────────────────────────────
        modelBuilder.Entity<ServiceChargeSetting>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MinRent).HasColumnType("decimal(18,2)");
            entity.Property(e => e.MaxRent).HasColumnType("decimal(18,2)");
            entity.Property(e => e.ServiceCharge).HasColumnType("decimal(18,2)");
        });

        // ── RewardSettings Configuration ─────────────────────────────────────
        modelBuilder.Entity<RewardSettings>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.InitialPaymentEarnRate).HasColumnType("decimal(18,4)");
            entity.Property(e => e.RegularPaymentEarnRate).HasColumnType("decimal(18,4)");
            entity.Property(e => e.RedemptionRate).HasColumnType("decimal(18,4)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
        });

        // ── CompanySettings Configuration ────────────────────────────────────
        modelBuilder.Entity<CompanySettings>(entity =>
        {
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
        });

        // ── ReversalRequest / MoneyApprovalAction Configuration ──────────────
        modelBuilder.Entity<ReversalRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.IssueKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.IssueType).IsRequired().HasMaxLength(40);
            entity.Property(e => e.Source).IsRequired().HasMaxLength(60);
            entity.Property(e => e.Reference).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.Detail).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.CheckoutRequestId).HasMaxLength(100);
            entity.Property(e => e.TenantName).HasMaxLength(200);
            entity.Property(e => e.House).HasMaxLength(60);
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.RequestedByUserId).HasMaxLength(64);
            entity.Property(e => e.RequestedByName).HasMaxLength(150);
            entity.Property(e => e.ResultMessage).HasMaxLength(500);
            entity.HasIndex(e => e.IssueKey);
            entity.HasIndex(e => e.Status);
        });
        modelBuilder.Entity<MoneyApprovalAction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(20);
            entity.Property(e => e.ApproverName).IsRequired().HasMaxLength(150);
            entity.Property(e => e.Decision).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Notes).HasMaxLength(300);
            entity.HasIndex(e => new { e.Kind, e.SubjectId });
        });

        // ── B2CPayout Configuration ──────────────────────────────────────────
        modelBuilder.Entity<B2CPayout>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Purpose).IsRequired().HasMaxLength(30);
            entity.Property(e => e.TenantName).HasMaxLength(200);
            entity.HasIndex(e => e.SettlementId);
            entity.Property(e => e.ReceiverPhone).IsRequired().HasMaxLength(15);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.RequestedByUserId).HasMaxLength(64);
            entity.Property(e => e.RequestedByName).HasMaxLength(150);
            entity.Property(e => e.ApprovedByUserId).HasMaxLength(64);
            entity.Property(e => e.ApprovedByName).HasMaxLength(150);
            entity.Property(e => e.RejectReason).HasMaxLength(300);
            entity.Property(e => e.SentByUserId).HasMaxLength(64);
            entity.Property(e => e.SentByName).HasMaxLength(150);
            entity.Property(e => e.ConversationId).HasMaxLength(100);
            entity.Property(e => e.ResultCode).HasMaxLength(40);
            entity.Property(e => e.ResultDesc).HasMaxLength(500);
            entity.Property(e => e.MpesaReceipt).HasMaxLength(40);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.RequestedAt);
            entity.HasIndex(e => e.ConversationId);
        });

        // ── ReconciliationReview Configuration ───────────────────────────────
        modelBuilder.Entity<MpesaCallbackLog>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CheckoutRequestId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Error).HasMaxLength(500);
            entity.HasIndex(e => e.CheckoutRequestId);
        });

        modelBuilder.Entity<ReconciliationReview>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.IssueKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.IssueType).IsRequired().HasMaxLength(40);
            entity.Property(e => e.Source).IsRequired().HasMaxLength(60);
            entity.Property(e => e.Reference).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.Detail).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.TenantName).HasMaxLength(200);
            entity.Property(e => e.House).HasMaxLength(60);
            entity.Property(e => e.CheckoutRequestId).HasMaxLength(100);
            entity.Property(e => e.Outcome).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Note).HasMaxLength(1000);
            entity.Property(e => e.MpesaAnswer).HasMaxLength(500);
            entity.Property(e => e.ReviewedByUserId).HasMaxLength(64);
            entity.Property(e => e.ReviewedByRole).HasMaxLength(40);
            entity.Property(e => e.ReviewedByName).HasMaxLength(150);
            entity.HasIndex(e => e.IssueKey).IsUnique();
            entity.HasIndex(e => e.ReviewedAt);
        });

        // ── RewardTransaction Configuration ──────────────────────────────────
        modelBuilder.Entity<RewardTransaction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TransactionType).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Source).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Points).HasColumnType("decimal(18,4)");
            entity.Property(e => e.AmountPaidOrRedeemed).HasColumnType("decimal(18,2)");
            entity.Property(e => e.BalanceAfter).HasColumnType("decimal(18,4)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.HasIndex(e => e.TenantId);
            entity.HasIndex(e => e.TransactionType);
            entity.HasOne(e => e.Tenant)
                  .WithMany()
                  .HasForeignKey(e => e.TenantId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // ── ComplaintType Configuration ──────────────────────────────────────
        modelBuilder.Entity<ComplaintType>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(150);
        });

        // ── ApprovalSequenceStep Configuration ──────────────────────────────
        modelBuilder.Entity<ApprovalSequenceStep>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Module).IsRequired().HasMaxLength(100);
        });

        // ── Complaint Configuration ──────────────────────────────────────────
        modelBuilder.Entity<Complaint>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TicketNumber).IsRequired().HasMaxLength(30);
            entity.Property(e => e.BillableAmount).HasColumnType("decimal(18,2)");
            entity.HasOne(c => c.ComplaintType)
                  .WithMany()
                  .HasForeignKey(c => c.ComplaintTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => e.Status);
        });

        // ── ComplaintAttachment Configuration ───────────────────────────────
        modelBuilder.Entity<ComplaintAttachment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Complaint)
                  .WithMany(c => c.Attachments)
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ComplaintApprovalAction Configuration ───────────────────────────
        modelBuilder.Entity<ComplaintApprovalAction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Complaint)
                  .WithMany(c => c.ApprovalActions)
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ComplaintStatusHistoryEntry Configuration ────────────────────────
        modelBuilder.Entity<ComplaintStatusHistoryEntry>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Complaint)
                  .WithMany(c => c.StatusHistory)
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ComplaintMessage Configuration ───────────────────────────────────
        modelBuilder.Entity<ComplaintMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SenderRole).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Message).IsRequired();
            entity.HasIndex(e => e.ComplaintId);
            entity.HasOne(e => e.Complaint)
                  .WithMany()
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ComplaintCheckoutAttempt Configuration ───────────────────────────────
        modelBuilder.Entity<ComplaintCheckoutAttempt>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount).HasPrecision(18, 2);
            entity.Property(e => e.ServiceChargeAmount).HasPrecision(18, 2);
            // One attempt per M-Pesa prompt, and one M-Pesa receipt per attempt (F4).
            entity.HasIndex(e => e.CheckoutRequestId).IsUnique();
            entity.Property(e => e.MpesaReceiptNumber).HasMaxLength(20);
            entity.HasIndex(e => e.MpesaReceiptNumber).IsUnique()
                  .HasFilter("[MpesaReceiptNumber] IS NOT NULL AND [MpesaReceiptNumber] <> ''")
                  .HasDatabaseName("UQ_ComplaintCheckoutAttempts_MpesaReceiptNumber");
            entity.HasOne(e => e.Complaint)
                  .WithMany()
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VacateCheckoutAttempt>(entity =>
        {
            entity.Property(e => e.ServiceChargeAmount).HasPrecision(18, 2);
            // One attempt per M-Pesa prompt, and one M-Pesa receipt per attempt (F4).
            entity.Property(e => e.CheckoutRequestId).IsRequired().HasMaxLength(100);
            entity.HasIndex(e => e.CheckoutRequestId).IsUnique().HasDatabaseName("UQ_VacateCheckoutAttempts_CheckoutRequestId");
            entity.Property(e => e.MpesaReceiptNumber).HasMaxLength(20);
            entity.HasIndex(e => e.MpesaReceiptNumber).IsUnique()
                  .HasFilter("[MpesaReceiptNumber] IS NOT NULL AND [MpesaReceiptNumber] <> ''")
                  .HasDatabaseName("UQ_VacateCheckoutAttempts_MpesaReceiptNumber");
        });

        // ── ComplaintInspection Configuration ────────────────────────────────────
        modelBuilder.Entity<ComplaintInspection>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ComplaintId, e.RoundNumber });
            entity.HasIndex(e => e.AgentId);
            entity.HasOne(e => e.Complaint)
                  .WithMany(c => c.Inspections)
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ComplaintWorkAttempt Configuration ───────────────────────────────────
        modelBuilder.Entity<ComplaintWorkAttempt>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Complaint)
                  .WithMany(c => c.WorkAttempts)
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ComplaintLandlordDecision Configuration ──────────────────────────────
        modelBuilder.Entity<ComplaintLandlordDecision>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Complaint)
                  .WithMany(c => c.LandlordDecisions)
                  .HasForeignKey(e => e.ComplaintId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Deduction Configuration ──────────────────────────────────────────
        modelBuilder.Entity<Deduction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
        });

        // ── Expense Configuration ────────────────────────────────────────────
        modelBuilder.Entity<Expense>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("GETUTCDATE()");
        });

        // ── TenantWarning Configuration ──────────────────────────────────────
        modelBuilder.Entity<TenantWarning>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ArrearsAtTime).HasColumnType("decimal(18,2)");
            entity.HasIndex(e => e.TenantId);
        });

        // ── Vacate Configuration ─────────────────────────────────────────────
        modelBuilder.Entity<VacateInspectionLine>(entity =>
        {
            entity.Property(e => e.AssessedAmount).HasColumnType("decimal(18,2)");
        });

        modelBuilder.Entity<VacateSettlement>(entity =>
        {
            entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
        });

        modelBuilder.Entity<VacateAppeal>(entity =>
        {
            entity.Property(e => e.Outcome).HasMaxLength(20);
            entity.Property(e => e.Response).HasMaxLength(1000);
        });

        modelBuilder.Entity<VacateForfeitedAdvance>(entity =>
        {
            entity.Property(e => e.TotalAdvanceAmount).HasColumnType("decimal(18,2)");
            entity.Property(e => e.AmountAppliedToDamages).HasColumnType("decimal(18,2)");
            entity.Property(e => e.AmountForfeitedUnused).HasColumnType("decimal(18,2)");
        });

        // ── House Listing Engagement ─────────────────────────────────────────
        modelBuilder.Entity<HouseListingLike>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Both indexes are already live in the database (UQ_HouseListingLike_Explorer /
            // UQ_HouseListingLike_Device) — this just brings the model source in sync with reality,
            // no new migration needed since neither constraint is missing physically.
            entity.HasIndex(e => new { e.HouseId, e.ExplorerId }).IsUnique().HasDatabaseName("UQ_HouseListingLike_Explorer");
            entity.HasIndex(e => new { e.HouseId, e.AnonymousDeviceId }).IsUnique().HasDatabaseName("UQ_HouseListingLike_Device");
            entity.HasOne<House>().WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HouseListingRating>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.HouseId, e.ExplorerId }).IsUnique();
            entity.HasOne<House>().WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HouseListingComment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CommenterName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Comment).IsRequired();
            entity.HasOne<House>().WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HouseListingBookmark>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.HouseId, e.ExplorerId }).IsUnique();
            entity.HasOne<House>().WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── ListingViewingSession Configuration ──────────────────────────────
        modelBuilder.Entity<ListingViewingSession>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne<House>().WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.Status, e.AgentId, e.ScheduledAt });
        });

        // ── ExplorerInterest Configuration ───────────────────────────────────
        modelBuilder.Entity<ExplorerInterest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.HouseId, e.Status });
            entity.HasIndex(e => new { e.ExplorerId, e.Status });
            entity.HasOne<House>().WithMany().HasForeignKey(e => e.HouseId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── SessionMessage Configuration ──────────────────────────────────────
        modelBuilder.Entity<SessionMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SenderRole).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Message).IsRequired();
            entity.HasIndex(e => e.SessionId);
            entity.HasIndex(e => new { e.SessionId, e.AgentId });
            entity.HasOne(e => e.Session)
                  .WithMany()
                  .HasForeignKey(e => e.SessionId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // ── WeeklyDefaultPassword Configuration ──────────────────────────────
        modelBuilder.Entity<WeeklyDefaultPassword>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.ToTable("WeeklyDefaultPasswords");
        });

        // ── WeeklyPasswordSubscriber Configuration ───────────────────────────
        modelBuilder.Entity<WeeklyPasswordSubscriber>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.AdminId).IsUnique();
            entity.ToTable("WeeklyPasswordSubscribers");
        });

        // ── WeeklyClientPassword Configuration ───────────────────────────────
        modelBuilder.Entity<WeeklyClientPassword>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.ToTable("WeeklyClientPasswords");
        });

        // ── WeeklyClientPasswordSubscriber Configuration ─────────────────────
        modelBuilder.Entity<WeeklyClientPasswordSubscriber>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.AdminId).IsUnique();
            entity.ToTable("WeeklyClientPasswordSubscribers");
        });

        // ── AgreementTemplate Configuration ─────────────────────────────────
        modelBuilder.Entity<AgreementTemplate>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FilePath).IsRequired();
            entity.HasIndex(e => e.Role).IsUnique();
            entity.ToTable("AgreementTemplates");
        });

        // ── AgreementTemplateHistory Configuration ──────────────────────────
        modelBuilder.Entity<AgreementTemplateHistory>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FilePath).IsRequired();
            entity.HasIndex(e => new { e.Role, e.Version });
            entity.ToTable("AgreementTemplateHistories");
        });

        // ── UserAgreement Configuration ────────────────────────────────────
        modelBuilder.Entity<UserAgreement>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.PortalUserId).IsUnique();
            entity.ToTable("UserAgreements");
        });

        // ── UserIdDocument Configuration ───────────────────────────────────
        modelBuilder.Entity<UserIdDocument>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.PortalUserId).IsUnique();
            entity.ToTable("UserIdDocuments");
        });

        // ── Global soft-delete filters ───────────────────────────────────────
        modelBuilder.Entity<PortalUser>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<Admin>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<Flat>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<House>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<Notification>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<ServiceChargeSetting>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<Payment>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<HouseType>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<ComplaintType>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<Complaint>().HasQueryFilter(e => !e.IsDeleted);
        modelBuilder.Entity<Expense>().HasQueryFilter(e => !e.IsDeleted);
    }
}
