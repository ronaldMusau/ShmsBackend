-- TEST DATABASE ONLY: QA FLATS billable grace period 3 -> 1 month, so QA tenants (moved in Oct 2026) can be billed
-- complaint charges directly. Safe to re-run.
USE [shms_database];
SET QUOTED_IDENTIFIER ON;
GO
UPDATE Flats SET BillableGracePeriodMonths = 1, UpdatedAt = SYSUTCDATETIME()
WHERE Id = '7E570000-0000-0000-0002-000000000A01';
SELECT FlatName, BillableGracePeriodMonths FROM Flats WHERE Id = '7E570000-0000-0000-0002-000000000A01';
GO
