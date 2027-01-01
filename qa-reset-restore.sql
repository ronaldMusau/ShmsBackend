-- TEST DATABASE ONLY (1 Jan 2027, #24 password reset test). Run AFTER the test.
-- Puts back the passwords and lock state that qa-reset-backup.sql copied, so every account on musauronald02@gmail.com
-- signs in with its old password again (locks from "This wasn't me" are cleared). Then removes the copy.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID('dbo.QaResetBackup') IS NULL BEGIN PRINT 'No backup found: run qa-reset-backup.sql before a test.'; RETURN; END

BEGIN TRAN;
UPDATE u SET u.PasswordHash = b.PasswordHash, u.IsLockedOut = b.IsLockedOut, u.FailedLoginAttempts = b.FailedLoginAttempts, u.UpdatedAt = SYSUTCDATETIME()
FROM PortalUsers u JOIN dbo.QaResetBackup b ON b.Id = u.Id AND b.Kind = 'Client';
PRINT CONCAT('Client accounts restored: ', @@ROWCOUNT);

UPDATE a SET a.PasswordHash = b.PasswordHash, a.IsLockedOut = b.IsLockedOut, a.FailedLoginAttempts = b.FailedLoginAttempts, a.UpdatedAt = SYSUTCDATETIME()
FROM Admins a JOIN dbo.QaResetBackup b ON b.Id = a.Id AND b.Kind = 'Staff';
PRINT CONCAT('Staff accounts restored: ', @@ROWCOUNT);

DROP TABLE dbo.QaResetBackup;
COMMIT;
PRINT 'Done. The old passwords work again.';
