-- TEST DATABASE ONLY. Makes QA-2 (qa-arrears@shms-test.invalid) a user who has not accepted the current terms yet,
-- so the first sign-in goes to the terms page (#25: an error shows on the sign-in page before that).
-- Safe to run again; QA-2 accepts the terms again during the test.
SET NOCOUNT ON;
DELETE FROM TermsAcceptances WHERE PortalUserId = '7E570000-0000-0000-0004-000000000A02';
SELECT @@ROWCOUNT AS AcceptancesRemoved;
