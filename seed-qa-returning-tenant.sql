-- TEST DATABASE ONLY (1 Jan 2027). #12: a returning tenant must not open anything from an earlier tenancy.
-- qa-vacate@shms-test.invalid moved out of QA-5 on 1 Jan 2027 (its moving-out notice, messages and settlement belong to
-- that tenancy). This script:
--   1. gives that earlier tenancy a repair request with a management message (a copy of QA-1's test request, moved to QA-5,
--      marked Closed), so there is an old complaint to try;
--   2. brings qa-vacate back into QA-5 for a new tenancy, the same way Add Tenant revives a former tenant
--      (TenancyCycle + 1, active, initial payment treated as done so the portal and app open).
-- Password stays TestTenant123!, app PIN 2580. Safe to run once; it stops if the tenant is already back.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Now datetime2 = SYSUTCDATETIME();
DECLARE @T uniqueidentifier = (SELECT Id FROM PortalUsers WHERE Email = 'qa-vacate@shms-test.invalid');
DECLARE @House uniqueidentifier = (SELECT h.Id FROM Houses h JOIN Flats f ON f.Id = h.FlatId
                                   WHERE f.FlatName = 'QA FLATS - TEST' AND h.HouseNumber = 'QA-5');
DECLARE @Src uniqueidentifier = 'CA655F64-912F-436F-A69C-383A62CDC97E';   -- QA-1's test repair request
DECLARE @Old int = (SELECT TenancyCycle FROM Tenants WHERE Id = @T);
DECLARE @NewComplaint uniqueidentifier = NEWID();

IF @T IS NULL OR @House IS NULL THROW 50000, 'qa-vacate tenant or house QA-5 not found', 1;
IF EXISTS (SELECT 1 FROM PortalUsers WHERE Id = @T AND IsDeleted = 0) THROW 50001, 'qa-vacate is already an active tenant; nothing changed', 1;
IF EXISTS (SELECT 1 FROM Tenants WHERE HouseId = @House AND Id <> @T) AND
   EXISTS (SELECT 1 FROM PortalUsers p JOIN Tenants t ON t.Id = p.Id WHERE t.HouseId = @House AND p.IsDeleted = 0 AND p.Id <> @T)
   THROW 50002, 'QA-5 has another tenant; nothing changed', 1;

BEGIN TRAN;

-- 1. An old-tenancy repair request with a management message.
INSERT INTO Complaints (Id, AgentCompletedAt, AgentCompletionNotes, AgentRedoCount, ApprovalAttemptNumber, BillableAmount,
    BillableExplanation, BillableTarget, BillableTargetOverrideReason, ClosedAt, ClosedByAdminId, ComplaintTypeId, CreatedAt,
    CurrentApprovalStepOrder, DeletedAt, Description, EscalatedAt, EscalatedToAgentId, EscalationNotes, FinalDecision,
    FinalDecisionAt, FlatId, HouseId, IsBillable, IsDeleted, LandlordActionedAt, LandlordDecision, LandlordDecisionNotes,
    LandlordId, LastReminderSentAt, NeedsResubmission, ReviewedAt, ReviewedByAdminId, RevokedAt, Status, TenancyCycle,
    TenantChargeDecidedAt, TenantChargeDecision, TenantChargeDeclineReason, TenantChargePaidAt, TenantChargePaidBy,
    TenantChargePaidByAdminId, TenantChargeReceipt, TenantCompletedAt, TenantId, TenantRejectionReason,
    TenantVerificationStatus, TicketNumber, UpdatedAt)
SELECT @NewComplaint, NULL, NULL, 0, ApprovalAttemptNumber, NULL,
    NULL, NULL, NULL, @Now, NULL, ComplaintTypeId, DATEADD(day, -20, @Now),
    NULL, NULL, '[TEST] Old tenancy: window latch broken (must not show to the returning tenant).', NULL, NULL, NULL, NULL,
    NULL, FlatId, @House, NULL, 0, NULL, NULL, NULL,
    LandlordId, NULL, 0, NULL, NULL, NULL, 'Closed', @Old,
    NULL, NULL, NULL, NULL, NULL,
    NULL, NULL, NULL, @T, NULL,
    NULL, 'QA-5-OLD-TENANCY-TEST', @Now
FROM Complaints WHERE Id = @Src;
IF @@ROWCOUNT <> 1 THROW 50003, 'QA-1 test request not found to copy', 1;

INSERT INTO ComplaintMessages (Id, ComplaintId, CreatedAt, IsReadByManagement, IsReadByTenant, Message, SenderRole, SenderUserId)
VALUES (NEWID(), @NewComplaint, DATEADD(day, -19, @Now), 1, 0, '[TEST] Old tenancy message from management: the fundi comes Monday.',
        'Management', (SELECT TOP 1 Id FROM Admins WHERE UserType = 0 AND IsDeleted = 0));

-- 2. The same person comes back to QA-5 for a new tenancy.
UPDATE PortalUsers SET IsDeleted = 0, DeletedAt = NULL, IsActive = 1, IsEmailVerified = 1, IsLockedOut = 0,
       FailedLoginAttempts = 0, UpdatedAt = @Now
WHERE Id = @T;
UPDATE Tenants SET HouseId = @House, TenancyCycle = @Old + 1, TenantStatus = 2, HasCompletedInitialPayment = 1,
       PointsBalance = 0, TemporaryInitialPassword = NULL
WHERE Id = @T;
UPDATE Houses SET OccupancyStatus = 'Occupied', UpdatedAt = @Now WHERE Id = @House;

COMMIT;

SELECT p.Email, t.TenancyCycle AS NowCycle, @Old AS OldCycle, h.HouseNumber, h.OccupancyStatus,
       (SELECT COUNT(*) FROM VacateRequests v WHERE v.TenantId = @T AND v.TenancyCycle = @Old) AS OldMovingOutNotices,
       (SELECT COUNT(*) FROM Complaints c WHERE c.TenantId = @T AND c.TenancyCycle = @Old) AS OldRequests,
       CAST(@NewComplaint AS varchar(36)) AS OldRequestId,
       (SELECT TOP 1 CAST(v.Id AS varchar(36)) FROM VacateRequests v WHERE v.TenantId = @T AND v.TenancyCycle = @Old ORDER BY v.CreatedAt DESC) AS OldNoticeId
FROM PortalUsers p JOIN Tenants t ON t.Id = p.Id JOIN Houses h ON h.Id = t.HouseId
WHERE p.Id = @T;
