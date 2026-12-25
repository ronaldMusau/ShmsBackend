-- =====================================================
-- SHMS test data for the 24 Dec 2026 fixes ("QA FLATS") - TEST DATABASE ONLY
-- =====================================================
-- One test property with five houses and five tenants, each set up for one scenario.
-- Accounts and what each is for: project doc claude/test-accounts.md.
-- Uses the existing test landlord and test agent from seed-vacate-test-scenarios.sql (run that first).
--
-- All QA tenants sign in with the same test password as the other test accounts (TestTenant123!).
--
--   QA-1  qa-points@shms-test.invalid      300 points (KES 1.50 at 0.005): whole-shilling redemption + receipt line
--   QA-2  qa-arrears@shms-test.invalid     Nov + Dec 2026 unpaid: moving-out blocked by arrears, overdue in Nairobi time
--   QA-3  qa-ahead@shms-test.invalid       paid to Jan 2027, Feb 2027 part-paid 6 of 10: forfeit warning, rent cut (#0c)
--   QA-4  qa-rentchange@shms-test.invalid  rent change 10 -> 12 applied from Jan 2027, Dec 2026 row missing: old rent (#0a)
--   QA-5  qa-vacate@shms-test.invalid      clean, paid to Dec 2026: full moving-out flow, messages badge, inspector phone
--
-- Flat: rent due day 5, grace 3 months, moving-out deadline day 28, rewards on, agent "Test Agent" assigned.
-- GUIDs: 7E570000-0000-0000-<block>-...A0n (A0n = QA-n). Safe to re-run: it inserts nothing if QA FLATS exists.
-- =====================================================

USE [shms_database];
SET QUOTED_IDENTIFIER ON;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @LandlordId uniqueidentifier = '7E570000-0000-0000-0001-000000000001';
DECLARE @AgentId    uniqueidentifier = '7E570000-0000-0000-0011-000000000001';
DECLARE @FlatId     uniqueidentifier = '7E570000-0000-0000-0002-000000000A01';
DECLARE @PasswordHash nvarchar(255) = '$2a$11$O5VcFJfBdUln78vNWTQID.9Mo.53528tvXMjqNeQ3ctqZqBmsmEwW'; -- TestTenant123!
DECLARE @Now datetime2 = SYSUTCDATETIME();
DECLARE @HouseTypeId uniqueidentifier = (SELECT TOP 1 Id FROM HouseTypes WHERE Name = 'Single Room' AND IsDeleted = 0);
DECLARE @ByUser uniqueidentifier = ISNULL((SELECT Id FROM Admins WHERE Id = '372267DF-7926-4343-9633-8458385AC971'), (SELECT TOP 1 Id FROM Admins ORDER BY CreatedAt));

IF @HouseTypeId IS NULL OR NOT EXISTS (SELECT 1 FROM Landlords WHERE Id = @LandlordId) OR NOT EXISTS (SELECT 1 FROM Agents WHERE Id = @AgentId)
BEGIN
    PRINT 'Missing the Single Room house type, the test landlord or the test agent. Run seed-vacate-test-scenarios.sql first.';
    RETURN;
END

IF EXISTS (SELECT 1 FROM Flats WHERE Id = @FlatId)
BEGIN
    PRINT 'QA FLATS already seeded - nothing inserted.';
    RETURN;
END

BEGIN TRY
    BEGIN TRANSACTION;

    INSERT INTO Flats (Id, FlatName, County, Constituency, Ward, LandlordId, RentDueDay, BillableGracePeriodMonths,
                       VacateNoticeDeadlineDay, SitDeposit, RewardEnabled, CreatedAt, UpdatedAt, IsDeleted)
    VALUES (@FlatId, N'QA FLATS - TEST', N'Nairobi', N'Embakasi East', N'Utawala', @LandlordId, 5, 3, 28, 0, 1, @Now, @Now, 0);

    INSERT INTO AgentFlats (AgentId, FlatId, AssignedAt) VALUES (@AgentId, @FlatId, @Now);

    -- One house type, one price (KES 10 rent, 10 deposit), except QA-4 which is already on its new rent of 12.
    INSERT INTO Houses (Id, HouseNumber, HouseTypeId, RentFee, DepositFee, Description, OccupancyStatus, PaymentStatus,
                        FlatId, CreatedAt, UpdatedAt, IsListingHidden, CommentsMuted, IsAwaitingExistingTenant, IsDeleted)
    VALUES
        ('7E570000-0000-0000-0003-000000000A01', 'QA-1', @HouseTypeId, 10, 10, 'QA - points',      'Occupied', 'Paid', @FlatId, @Now, @Now, 1, 0, 0, 0),
        ('7E570000-0000-0000-0003-000000000A02', 'QA-2', @HouseTypeId, 10, 10, 'QA - arrears',     'Occupied', 'Overdue', @FlatId, @Now, @Now, 1, 0, 0, 0),
        ('7E570000-0000-0000-0003-000000000A03', 'QA-3', @HouseTypeId, 10, 10, 'QA - paid ahead',  'Occupied', 'Paid', @FlatId, @Now, @Now, 1, 0, 0, 0),
        ('7E570000-0000-0000-0003-000000000A04', 'QA-4', @HouseTypeId, 12, 10, 'QA - rent change', 'Occupied', 'Paid', @FlatId, @Now, @Now, 1, 0, 0, 0),
        ('7E570000-0000-0000-0003-000000000A05', 'QA-5', @HouseTypeId, 10, 10, 'QA - moving out',  'Occupied', 'Paid', @FlatId, @Now, @Now, 1, 0, 0, 0);

    INSERT INTO PortalUsers (Id, Email, PasswordHash, FirstName, LastName, PhoneNumber,
                             IsActive, IsEmailVerified, PortalUserType, CreatedAt, UpdatedAt)
    VALUES
        ('7E570000-0000-0000-0004-000000000A01', 'qa-points@shms-test.invalid',     @PasswordHash, 'QA', 'Points',     '254700000201', 1, 1, 2, @Now, @Now),
        ('7E570000-0000-0000-0004-000000000A02', 'qa-arrears@shms-test.invalid',    @PasswordHash, 'QA', 'Arrears',    '254700000202', 1, 1, 2, @Now, @Now),
        ('7E570000-0000-0000-0004-000000000A03', 'qa-ahead@shms-test.invalid',      @PasswordHash, 'QA', 'Ahead',      '254700000203', 1, 1, 2, @Now, @Now),
        ('7E570000-0000-0000-0004-000000000A04', 'qa-rentchange@shms-test.invalid', @PasswordHash, 'QA', 'RentChange', '254700000204', 1, 1, 2, @Now, @Now),
        ('7E570000-0000-0000-0004-000000000A05', 'qa-vacate@shms-test.invalid',     @PasswordHash, 'QA', 'Vacate',     '254700000205', 1, 1, 2, @Now, @Now);

    INSERT INTO Tenants (Id, HouseId, TenantStatus, HasCompletedInitialPayment, TenancyCycle, LeaseStartMonth, LeaseStartYear, PointsBalance)
    VALUES
        ('7E570000-0000-0000-0004-000000000A01', '7E570000-0000-0000-0003-000000000A01', 2, 1, 1, 10, 2026, 300),
        ('7E570000-0000-0000-0004-000000000A02', '7E570000-0000-0000-0003-000000000A02', 2, 1, 1, 10, 2026, 0),
        ('7E570000-0000-0000-0004-000000000A03', '7E570000-0000-0000-0003-000000000A03', 2, 1, 1, 10, 2026, 0),
        ('7E570000-0000-0000-0004-000000000A04', '7E570000-0000-0000-0003-000000000A04', 2, 1, 1, 10, 2026, 0),
        ('7E570000-0000-0000-0004-000000000A05', '7E570000-0000-0000-0003-000000000A05', 2, 1, 1, 10, 2026, 0);

    -- Month rows. Status: 2 Paid, 3 PartiallyPaid, 4 Overdue. Type: 0 initial (rent + deposit), 1 rent.
    DECLARE @Rows TABLE (N int, Mo int, Yr int, Amount decimal(18,2), Paid decimal(18,2), Status int, PayType int, IsInitial bit, Rent decimal(18,2), Deposit decimal(18,2));
    INSERT INTO @Rows VALUES
        -- QA-1 points: Oct initial, Nov, Dec paid
        (1, 10, 2026, 20, 20, 2, 0, 1, 10, 10), (1, 11, 2026, 10, 10, 2, 1, 0, 10, NULL), (1, 12, 2026, 10, 10, 2, 1, 0, 10, NULL),
        -- QA-2 arrears: Oct initial paid, Nov and Dec unpaid
        (2, 10, 2026, 20, 20, 2, 0, 1, 10, 10), (2, 11, 2026, 10, 0, 4, 1, 0, 10, NULL),  (2, 12, 2026, 10, 0, 4, 1, 0, 10, NULL),
        -- QA-3 ahead: paid to Jan 2027, Feb 2027 part-paid 6 of 10
        (3, 10, 2026, 20, 20, 2, 0, 1, 10, 10), (3, 11, 2026, 10, 10, 2, 1, 0, 10, NULL), (3, 12, 2026, 10, 10, 2, 1, 0, 10, NULL),
        (3, 1, 2027, 10, 10, 2, 1, 0, 10, NULL), (3, 2, 2027, 10, 6, 3, 1, 0, 10, NULL),
        -- QA-4 rent change: Oct initial, Nov paid at 10; NO Dec row (created later, must be at the old rent 10)
        (4, 10, 2026, 20, 20, 2, 0, 1, 10, 10), (4, 11, 2026, 10, 10, 2, 1, 0, 10, NULL),
        -- QA-5 moving out: Oct initial, Nov, Dec paid
        (5, 10, 2026, 20, 20, 2, 0, 1, 10, 10), (5, 11, 2026, 10, 10, 2, 1, 0, 10, NULL), (5, 12, 2026, 10, 10, 2, 1, 0, 10, NULL);

    INSERT INTO Payments (Id, TenantId, HouseId, FlatId, LandlordId,
                          Amount, AmountPaid, Balance, RentAmount, DepositAmount,
                          PaymentStatus, PaymentType, PaymentMethod, MpesaReceiptNumber,
                          DueDate, PaidAt, Month, Year, RetryCount, Description, Notes,
                          IsInitialPayment, TenancyCycle, IsDeleted, CreatedAt, UpdatedAt)
    SELECT CAST('7E570000-0000-0000-0006-0000A' + CAST(r.N AS varchar(1)) + CAST(r.Yr AS varchar(4)) + RIGHT('0' + CAST(r.Mo AS varchar(2)), 2) AS uniqueidentifier),
           CAST('7E570000-0000-0000-0004-000000000A0' + CAST(r.N AS varchar(1)) AS uniqueidentifier),
           CAST('7E570000-0000-0000-0003-000000000A0' + CAST(r.N AS varchar(1)) AS uniqueidentifier),
           @FlatId, @LandlordId,
           r.Amount, r.Paid, r.Amount - r.Paid, r.Rent, r.Deposit,
           r.Status, r.PayType,
           CASE WHEN r.Paid > 0 THEN 0 END,
           CASE WHEN r.Paid > 0 THEN 'QA' + CAST(r.N AS varchar(1)) + CAST(r.Yr AS varchar(4)) + RIGHT('0' + CAST(r.Mo AS varchar(2)), 2) END,
           DATEFROMPARTS(r.Yr, r.Mo, 5),
           CASE WHEN r.Paid > 0 THEN DATEFROMPARTS(r.Yr, r.Mo, 1) END,
           r.Mo, r.Yr, 0,
           CASE WHEN r.IsInitial = 1 THEN 'QA - Initial payment (deposit + first rent)'
                ELSE 'QA - Rent ' + DATENAME(month, DATEFROMPARTS(r.Yr, r.Mo, 1)) + ' ' + CAST(r.Yr AS varchar(4)) END,
           'QA SEED - seed-qa-fixes-2026-12.sql',
           r.IsInitial, 1, 0, @Now, @Now
    FROM @Rows r;

    -- QA-4: a rent change 10 -> 12 from January 2027, already applied (old rent recorded, #0a).
    INSERT INTO PendingRentChanges (Id, HouseId, NewRentFee, NewDepositFee, OldRentFee, OldDepositFee,
                                    EffectiveMonth, EffectiveYear, CreatedAt, AppliedAt, CreatedByUserId)
    VALUES ('7E570000-0000-0000-000E-000000000A04', '7E570000-0000-0000-0003-000000000A04', 12, 10, 10, 10, 1, 2027, @Now, @Now, ISNULL(@ByUser, @LandlordId));

    COMMIT TRANSACTION;
    PRINT 'QA FLATS seeded: 5 houses, 5 tenants, test agent assigned.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'Seeding failed - nothing inserted: ' + ERROR_MESSAGE();
    THROW;
END CATCH
GO

SELECT h.HouseNumber, u.Email, h.RentFee, t.PointsBalance,
       (SELECT COUNT(*) FROM Payments p WHERE p.TenantId = t.Id AND p.IsDeleted = 0) AS MonthRows
FROM Houses h JOIN Tenants t ON t.HouseId = h.Id JOIN PortalUsers u ON u.Id = t.Id
WHERE h.FlatId = '7E570000-0000-0000-0002-000000000A01' ORDER BY h.HouseNumber;
GO
