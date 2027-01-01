-- TEST DATABASE ONLY (1 Jan 2027). One test notification of each kind for the notification-link check, all marked [TEST].
-- Each person gets: real records (should open), one whose record is gone (should say "This is no longer available"),
-- and one about a prompt that paid nothing (should open nothing). Also sets the test agent's password to TestTenant123!
-- (copied from the QA tenants' stored hash) so every client test account uses the same password.
-- Safe to run again: it first removes the [TEST] notices it made before.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Now datetime2 = SYSUTCDATETIME();
DECLARE @Gone uniqueidentifier = '7E570000-0000-0000-00FF-00000000DEAD';   -- no record has this id
DECLARE @Specific int = 9;                                                 -- NotificationAudience.SpecificUser

DECLARE @Tenant uniqueidentifier = (SELECT Id FROM PortalUsers WHERE Email = 'qa-points@shms-test.invalid');
DECLARE @Landlord uniqueidentifier = (SELECT Id FROM PortalUsers WHERE Email = 'test-landlord@shms-test.invalid' AND PortalUserType = 0);
DECLARE @Agent uniqueidentifier = (SELECT Id FROM PortalUsers WHERE Email = 'test-agent@shms-test.invalid' AND PortalUserType = 1);
DECLARE @Explorer uniqueidentifier = (SELECT Id FROM PortalUsers WHERE Email = 'qa-explorer@shms-test.invalid' AND PortalUserType = 3);
DECLARE @SuperAdmin uniqueidentifier = (SELECT TOP 1 Id FROM Admins WHERE LOWER(Email) = 'musauronald02@gmail.com' AND UserType = 0 AND IsDeleted = 0);

DECLARE @Complaint uniqueidentifier = (SELECT TOP 1 Id FROM Complaints WHERE TenantId = @Tenant ORDER BY CreatedAt DESC);
DECLARE @Payment uniqueidentifier = (SELECT TOP 1 Id FROM Payments WHERE TenantId = @Tenant AND AmountPaid > 0 ORDER BY Year DESC, Month DESC);
DECLARE @QaFlat uniqueidentifier = (SELECT TOP 1 Id FROM Flats WHERE FlatName = 'QA FLATS - TEST');
DECLARE @Vacate uniqueidentifier = (SELECT TOP 1 v.Id FROM VacateRequests v JOIN PortalUsers u ON u.Id = v.TenantId WHERE u.Email = 'qa-vacate@shms-test.invalid' ORDER BY v.CreatedAt DESC);
DECLARE @Session uniqueidentifier = (SELECT TOP 1 Id FROM ListingViewingSessions WHERE ExplorerId = @Explorer ORDER BY ScheduledAt DESC);
DECLARE @Interest uniqueidentifier = (SELECT TOP 1 Id FROM ExplorerInterests WHERE ExplorerId = @Explorer);
DECLARE @Reversal uniqueidentifier = (SELECT TOP 1 Id FROM ReversalRequests ORDER BY RequestedAt DESC);
DECLARE @Payout uniqueidentifier = (SELECT TOP 1 Id FROM B2CPayouts ORDER BY RequestedAt DESC);

BEGIN TRAN;
DELETE FROM Notifications WHERE Message LIKE '[[]TEST]%';

UPDATE p SET PasswordHash = (SELECT PasswordHash FROM PortalUsers WHERE Email = 'qa-points@shms-test.invalid'),
             FailedLoginAttempts = 0, IsLockedOut = 0, UpdatedAt = @Now
FROM PortalUsers p WHERE p.Id = @Agent;

DECLARE @N TABLE (UserId uniqueidentifier, Msg nvarchar(500), Cat nvarchar(50), EType nvarchar(50), EId uniqueidentifier);
INSERT INTO @N VALUES
 -- Tenant QA-1 (qa-points@)
 (@Tenant, '[TEST] Update on your repair request (should open the request).', 'property', 'Complaint', @Complaint),
 (@Tenant, '[TEST] Payment received. Amount: KES 1. (should open the payment)', 'payment', 'Payment', @Payment),
 (@Tenant, '[TEST] You earned 5 points! (should open Points)', 'rewards', 'PointsEarned', @Payment),
 (@Tenant, '[TEST] You cancelled the prompt. No money was taken. (should open nothing)', 'payment', NULL, NULL),
 (@Tenant, '[TEST] A repair request that was removed (should say no longer available).', 'property', 'Complaint', @Gone),
 -- Landlord (test-landlord@)
 (@Landlord, '[TEST] A repair request on your flat (should open it).', 'property', 'Complaint', @Complaint),
 (@Landlord, '[TEST] A moving-out notice on your flat (should open it).', 'property', 'Vacate', @Vacate),
 (@Landlord, '[TEST] An edit to your flat "QA FLATS - TEST" requires your final approval. (should open Approvals)', 'property', 'FlatEdit', @QaFlat),
 (@Landlord, '[TEST] Your flat details were updated (should open the flat).', 'property', 'Flat', @QaFlat),
 (@Landlord, '[TEST] A moving-out notice that was removed (should say no longer available).', 'property', 'Vacate', @Gone),
 -- Agent (test-agent@)
 (@Agent, '[TEST] A repair request to inspect (should open it).', 'property', 'Complaint', @Complaint),
 (@Agent, '[TEST] A moving-out inspection (should open it).', 'property', 'Vacate', @Vacate),
 (@Agent, '[TEST] A viewing session for you (should open it).', 'property', 'ListingViewingSession', @Session),
 (@Agent, '[TEST] An explorer is interested in a house (should open Viewings).', 'property', 'ExplorerInterest', @Interest),
 (@Agent, '[TEST] A flat assigned to you (should open the flat).', 'property', 'Flat', @QaFlat),
 -- Explorer (qa-explorer@)
 (@Explorer, '[TEST] Your viewing was accepted (should open the viewing).', 'property', 'ListingViewingSession', @Session),
 (@Explorer, '[TEST] New message from your agent (should open the conversation in the app).', 'property', 'ListingViewingSession', @Session),
 (@Explorer, '[TEST] Your interest was sent (should open Viewings).', 'property', 'ExplorerInterest', @Interest),
 (@Explorer, '[TEST] A viewing that was removed (should say no longer available).', 'property', 'ListingViewingSession', @Gone),
 -- SuperAdmin (staff portal)
 (@SuperAdmin, '[TEST] A repair request needs your approval (should open it).', 'property', 'Complaint', @Complaint),
 (@SuperAdmin, '[TEST] A moving-out notice (should open it).', 'property', 'Vacate', @Vacate),
 (@SuperAdmin, '[TEST] A flat edit needs your approval (should open the flat).', 'property', 'FlatEdit', @QaFlat),
 (@SuperAdmin, '[TEST] A payment reversal needs your approval (should open Approvals).', 'payment', 'Reversal', ISNULL(@Reversal, @Gone)),
 (@SuperAdmin, '[TEST] A payout needs your approval (should open Approvals).', 'payment', 'Payout', ISNULL(@Payout, @Gone)),
 (@SuperAdmin, '[TEST] Security alert: test alert (should open the Security centre).', 'security', 'SecurityEvent', NULL),
 (@SuperAdmin, '[TEST] An explorer is interested in a house (should open Explorers).', 'property', 'ExplorerInterest', @Interest),
 (@SuperAdmin, '[TEST] QA Points: the tenant cancelled the prompt. (should open nothing)', 'payment', NULL, NULL),
 (@SuperAdmin, '[TEST] A repair request that was removed (should say no longer available).', 'property', 'Complaint', @Gone);

INSERT INTO Notifications (Id, TargetUserId, Audience, Message, Category, EntityType, EntityId, IsRead, CreatedAt, IsDeleted)
SELECT NEWID(), CAST(UserId AS nvarchar(100)), @Specific, Msg, Cat, EType, EId, 0, @Now, 0
FROM @N
WHERE UserId IS NOT NULL AND (EType IS NULL OR EType = 'SecurityEvent' OR EId IS NOT NULL);
PRINT CONCAT('Test notifications added: ', @@ROWCOUNT);
COMMIT;

SELECT CASE WHEN @Tenant IS NULL THEN 'missing' ELSE 'ok' END AS Tenant,
       CASE WHEN @Landlord IS NULL THEN 'missing' ELSE 'ok' END AS Landlord,
       CASE WHEN @Agent IS NULL THEN 'missing' ELSE 'ok' END AS Agent,
       CASE WHEN @Explorer IS NULL THEN 'missing' ELSE 'ok' END AS Explorer,
       CASE WHEN @SuperAdmin IS NULL THEN 'missing' ELSE 'ok' END AS SuperAdmin,
       CASE WHEN @Complaint IS NULL THEN 'none' ELSE 'ok' END AS Complaint,
       CASE WHEN @Vacate IS NULL THEN 'none' ELSE 'ok' END AS Vacate,
       CASE WHEN @Session IS NULL THEN 'none' ELSE 'ok' END AS Viewing,
       CASE WHEN @Interest IS NULL THEN 'none' ELSE 'ok' END AS Interest,
       CASE WHEN @Reversal IS NULL THEN 'none' ELSE 'ok' END AS Reversal,
       CASE WHEN @Payout IS NULL THEN 'none' ELSE 'ok' END AS Payout;
