-- TEST DATABASE ONLY (1 Jan 2027). Resets the authenticator of every staff account on musauronald02@gmail.com
-- (SuperAdmin, Admin, Manager, Accountant, Secretary), the same as a SuperAdmin reset on the Authenticators tab:
-- secret and recovery codes removed, open sign-in codes cancelled, signed out everywhere, set-up deadline restarted.
-- At each account's next sign-in: password, then an emailed code, then a new QR code named with the role
-- ("Romah Estates: Manager · musauronald02@gmail.com"). Passwords are not touched.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @Email nvarchar(256) = 'musauronald02@gmail.com';
DECLARE @Now datetime2 = SYSUTCDATETIME();
DECLARE @Ids TABLE (Id uniqueidentifier PRIMARY KEY);
INSERT INTO @Ids SELECT Id FROM Admins WHERE LOWER(Email) = @Email AND IsDeleted = 0;

BEGIN TRAN;
UPDATE Admins SET TotpSecretEnc = NULL, TotpEnabledAt = NULL, TotpLastStep = 0, RecoveryRequestedAt = NULL,
                  AuthenticatorGraceFrom = @Now, UpdatedAt = @Now
WHERE Id IN (SELECT Id FROM @Ids);
PRINT CONCAT('Authenticators reset: ', @@ROWCOUNT);

DELETE FROM AdminRecoveryCodes WHERE AdminId IN (SELECT Id FROM @Ids);
UPDATE LoginChallenges SET Burned = 1 WHERE AdminId IN (SELECT Id FROM @Ids) AND UsedAt IS NULL AND Burned = 0;
UPDATE UserSessions SET RevokedAt = @Now, RevokedReason = 'AuthenticatorReset'
WHERE UserId IN (SELECT Id FROM @Ids) AND UserKind = 'Admin' AND RevokedAt IS NULL;
PRINT CONCAT('Staff sessions signed out: ', @@ROWCOUNT);
COMMIT;

SELECT CAST(UserType AS int) AS UserType, FirstName, CASE WHEN TotpEnabledAt IS NULL THEN 'to set up' ELSE 'still set' END AS Authenticator
FROM Admins WHERE Id IN (SELECT Id FROM @Ids) ORDER BY UserType;
