-- Round off the cents already stored (Ronald, 24 Dec 2026: money is whole shillings only).
-- Back up the database before running this (command given with it).
--
-- What it does:
--  1. Lists every money column in every table that still holds cents (before).
--  2. Rounds, all in one transaction (nothing changes if any step fails):
--     - Houses rent and deposit, rent changes (new and old), service charges: to the nearest shilling;
--       band edges so every whole rent stays in its band.
--     - Month rows still owing with cents: the cents owed are written off (1.99 owing becomes 1 owing). Money
--       actually paid is never changed; a row left owing 0 is marked Paid.
--  3. Lists the money columns that still hold cents (after) - these are records of money already paid, kept as paid.

SET NOCOUNT ON;
SET XACT_ABORT ON;

PRINT '=== BEFORE: money columns holding cents ===';
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'SELECT ''' + c.TABLE_NAME + N'.' + c.COLUMN_NAME + N''' AS ColumnName, COUNT(*) AS RowsWithCents FROM ['
    + c.TABLE_NAME + N'] WHERE [' + c.COLUMN_NAME + N'] <> FLOOR([' + c.COLUMN_NAME + N']) HAVING COUNT(*) > 0 UNION ALL '
FROM INFORMATION_SCHEMA.COLUMNS c
JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_NAME = c.TABLE_NAME AND t.TABLE_TYPE = 'BASE TABLE'
WHERE c.DATA_TYPE = 'decimal' AND c.COLUMN_NAME NOT LIKE '%Percent%' AND c.COLUMN_NAME NOT LIKE '%Rate%'
  AND c.COLUMN_NAME NOT LIKE '%Points%' AND c.COLUMN_NAME NOT LIKE '%Latitude%' AND c.COLUMN_NAME NOT LIKE '%Longitude%';
IF LEN(@sql) > 0
BEGIN
    SET @sql = LEFT(@sql, LEN(@sql) - LEN(N' UNION ALL')) + N' ORDER BY 1';
    EXEC sp_executesql @sql;
END

BEGIN TRANSACTION;

UPDATE Houses SET RentFee = ROUND(RentFee, 0), DepositFee = ROUND(DepositFee, 0)
WHERE RentFee <> FLOOR(RentFee) OR DepositFee <> FLOOR(DepositFee);
PRINT CONCAT('Houses rounded: ', @@ROWCOUNT);

UPDATE PendingRentChanges SET NewRentFee = ROUND(NewRentFee, 0), NewDepositFee = ROUND(NewDepositFee, 0),
    OldRentFee = ROUND(OldRentFee, 0), OldDepositFee = ROUND(OldDepositFee, 0)
WHERE NewRentFee <> FLOOR(NewRentFee) OR NewDepositFee <> FLOOR(NewDepositFee)
   OR OldRentFee <> FLOOR(OldRentFee) OR OldDepositFee <> FLOOR(OldDepositFee);
PRINT CONCAT('Rent changes rounded: ', @@ROWCOUNT);

-- Band edges: MinRent up and MaxRent down, so every whole-shilling rent stays in the same band as before.
UPDATE ServiceChargeSettings SET MinRent = CEILING(MinRent), MaxRent = FLOOR(MaxRent), ServiceCharge = ROUND(ServiceCharge, 0)
WHERE MinRent <> FLOOR(MinRent) OR MaxRent <> FLOOR(MaxRent) OR ServiceCharge <> FLOOR(ServiceCharge);
PRINT CONCAT('Service charge bands rounded: ', @@ROWCOUNT);

-- Month rows still owing cents: write the cents owed off. Paid money is kept exactly.
-- PaymentStatus 2 = Paid.
UPDATE Payments
SET Balance = FLOOR(Balance),
    Amount = AmountPaid + FLOOR(Balance),
    PaymentStatus = CASE WHEN FLOOR(Balance) = 0 THEN 2 ELSE PaymentStatus END,
    UpdatedAt = SYSUTCDATETIME()
WHERE IsDeleted = 0 AND Balance > 0 AND Balance <> FLOOR(Balance);
PRINT CONCAT('Month rows with cents owing written off: ', @@ROWCOUNT);

COMMIT TRANSACTION;

PRINT '=== AFTER: money columns still holding cents (money already paid, kept as paid) ===';
IF LEN(@sql) > 0 EXEC sp_executesql @sql;
