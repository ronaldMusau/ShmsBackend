-- QA-5 test settlement only: rewrite the old description in the new wording (KES 11 damages - KES 10 deposit = KES 1).
SET NOCOUNT ON;
UPDATE VacateSettlements
SET Description = N'Damages KES 11, less your KES 10 deposit. Left to pay: KES 1.'
WHERE VacateRequestId = '3be2f05d-1087-45c5-89a1-fad1b45ceb8d' AND IsVoided = 0 AND Direction = 'TenantOwes' AND Amount = 1;
SELECT @@ROWCOUNT AS RowsUpdated;
