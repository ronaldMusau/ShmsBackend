-- TEST DATABASE ONLY (1 Jan 2027, #24 password reset test). Run BEFORE the test.
-- Keeps a copy of the current password (as stored, hashed) and lock state of every account on musauronald02@gmail.com,
-- client and staff, so qa-reset-restore.sql can put them back exactly after the test. No password is written here.
-- Running it again refreshes the copy (only run it again before a new test, never in the middle of one).
SET NOCOUNT ON;
DECLARE @Email nvarchar(256) = 'musauronald02@gmail.com';

IF OBJECT_ID('dbo.QaResetBackup') IS NOT NULL DROP TABLE dbo.QaResetBackup;
CREATE TABLE dbo.QaResetBackup (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    Kind nvarchar(10) NOT NULL,
    Account nvarchar(20) NOT NULL,
    PasswordHash nvarchar(max) NOT NULL,
    IsLockedOut bit NOT NULL,
    FailedLoginAttempts int NOT NULL
);

INSERT INTO dbo.QaResetBackup (Id, Kind, Account, PasswordHash, IsLockedOut, FailedLoginAttempts)
SELECT Id, 'Client',
       CASE PortalUserType WHEN 0 THEN 'Landlord' WHEN 1 THEN 'Agent' WHEN 2 THEN 'Tenant' WHEN 3 THEN 'Explorer' END,
       PasswordHash, IsLockedOut, FailedLoginAttempts
FROM PortalUsers WHERE LOWER(Email) = @Email AND IsDeleted = 0;

INSERT INTO dbo.QaResetBackup (Id, Kind, Account, PasswordHash, IsLockedOut, FailedLoginAttempts)
SELECT Id, 'Staff', CAST(UserType AS nvarchar(20)), PasswordHash, IsLockedOut, FailedLoginAttempts
FROM Admins WHERE LOWER(Email) = @Email AND IsDeleted = 0;

SELECT Kind, Account, IsLockedOut FROM dbo.QaResetBackup ORDER BY Kind, Account;
PRINT 'Backup taken. Run qa-reset-restore.sql after the test.';
