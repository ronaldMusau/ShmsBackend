-- TEST DATABASE ONLY. One email with two client accounts, for the portal and app "Which account?" step.
-- Login: qa-multi@shms-test.invalid / TestTenant123!  (app PIN 2580 when asked)
--   * Landlord "QA Multi" (agency "QA MULTI - TEST", no flats)
--   * Explorer "QA Multi"
-- Safe to run again: does nothing if the accounts exist.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @LandlordId uniqueidentifier = '7E570000-0000-0000-0001-00000000AB01';
DECLARE @ExplorerId uniqueidentifier = '7E570000-0000-0000-0005-00000000AB02';
DECLARE @PasswordHash nvarchar(255) = '$2a$11$O5VcFJfBdUln78vNWTQID.9Mo.53528tvXMjqNeQ3ctqZqBmsmEwW'; -- TestTenant123!
DECLARE @Now datetime2 = SYSUTCDATETIME();

IF EXISTS (SELECT 1 FROM PortalUsers WHERE Email = 'qa-multi@shms-test.invalid')
BEGIN
    PRINT 'qa-multi accounts already exist, nothing changed.';
    SELECT Id, PortalUserType FROM PortalUsers WHERE Email = 'qa-multi@shms-test.invalid';
    RETURN;
END

BEGIN TRAN;
INSERT INTO PortalUsers (Id, Email, PasswordHash, FirstName, LastName, PhoneNumber, IsActive, IsEmailVerified, PortalUserType, CreatedAt, UpdatedAt)
VALUES (@LandlordId, 'qa-multi@shms-test.invalid', @PasswordHash, 'QA', 'Multi', '254700000401', 1, 1, 0, @Now, @Now),
       (@ExplorerId, 'qa-multi@shms-test.invalid', @PasswordHash, 'QA', 'Multi', '254700000401', 1, 1, 3, @Now, @Now);
INSERT INTO Landlords (Id, AgencyName) VALUES (@LandlordId, N'QA MULTI - TEST');
INSERT INTO Explorers (Id) VALUES (@ExplorerId);
COMMIT;

SELECT Email, CASE PortalUserType WHEN 0 THEN 'Landlord' WHEN 3 THEN 'Explorer' END AS Account
FROM PortalUsers WHERE Email = 'qa-multi@shms-test.invalid';
