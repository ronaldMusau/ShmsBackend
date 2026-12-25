-- =====================================================
-- Fill Payments.PointsApplied for months redeemed before the column existed (run once, after the migration).
-- Points part = what was paid, minus credit, minus M-Pesa receipts applied. Never below 0. Safe to re-run:
-- only rows still without a value are touched.
-- =====================================================
USE [shms_database];
SET QUOTED_IDENTIFIER ON;
GO
SET NOCOUNT ON;

UPDATE p
SET p.PointsApplied = CASE WHEN x.PointsPart > 0 THEN x.PointsPart ELSE 0 END
FROM Payments p
CROSS APPLY (
    SELECT p.AmountPaid - ISNULL(p.CreditApplied, 0)
         - ISNULL((SELECT SUM(a.AmountApplied) FROM PaymentApplications a WHERE a.PaymentId = p.Id), 0) AS PointsPart
) x
WHERE p.RedemptionReference IS NOT NULL AND p.PointsApplied IS NULL;

PRINT CONCAT('Months filled: ', @@ROWCOUNT);

SELECT TOP 20 p.Month, p.Year, p.AmountPaid, p.CreditApplied, p.PointsApplied, p.RedemptionReference, p.PaymentMethod
FROM Payments p WHERE p.RedemptionReference IS NOT NULL ORDER BY p.UpdatedAt DESC;
GO
