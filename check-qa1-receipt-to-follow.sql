-- READ ONLY (1 Jan 2027). Where QA-1's "Receipt to follow" line on January 2027 came from. Changes nothing.
SET NOCOUNT ON;
DECLARE @Tenant uniqueidentifier = (SELECT Id FROM PortalUsers WHERE Email = 'qa-points@shms-test.invalid');

PRINT '--- 1. Lines with no receipt on any QA-1 month';
SELECT p.Year, p.Month, a.AmountApplied, a.CheckoutRequestId,
       CONVERT(varchar(19), DATEADD(hour, 3, a.AppliedAt), 120) AS AppliedEAT
FROM PaymentApplications a JOIN Payments p ON p.Id = a.PaymentId
WHERE p.TenantId = @Tenant AND ISNULL(a.MpesaReceiptNumber, '') = ''
ORDER BY a.AppliedAt;

PRINT '--- 2. The prompt behind each such line';
SELECT c.CheckoutRequestId, c.AttemptStatus, c.ResultCode, c.ResultDesc, c.RequestedAmount, c.ServiceChargeAmount,
       CONVERT(varchar(19), DATEADD(hour, 3, c.CreatedAt), 120) AS CreatedEAT,
       CONVERT(varchar(19), DATEADD(hour, 3, c.ProcessedAt), 120) AS ProcessedEAT
FROM PaymentCheckoutAttempts c
WHERE c.CheckoutRequestId IN (SELECT a.CheckoutRequestId FROM PaymentApplications a JOIN Payments p ON p.Id = a.PaymentId
                              WHERE p.TenantId = @Tenant AND ISNULL(a.MpesaReceiptNumber, '') = '');

PRINT '--- 3. Any M-Pesa callback ever received for those prompts';
SELECT l.CheckoutRequestId, l.ResultCode, l.Applied, LEFT(l.Error, 120) AS Error,
       CONVERT(varchar(19), DATEADD(hour, 3, l.ReceivedAt), 120) AS ReceivedEAT
FROM MpesaCallbackLogs l
WHERE l.CheckoutRequestId IN (SELECT a.CheckoutRequestId FROM PaymentApplications a JOIN Payments p ON p.Id = a.PaymentId
                              WHERE p.TenantId = @Tenant AND ISNULL(a.MpesaReceiptNumber, '') = '');

PRINT '--- 4. Reconciliation record for those prompts';
SELECT r.Reference, r.IssueType, r.Outcome, r.Note, r.Amount, r.ReviewedByName, LEFT(r.Detail, 120) AS Detail
FROM ReconciliationReviews r
WHERE r.CheckoutRequestId IN (SELECT a.CheckoutRequestId FROM PaymentApplications a JOIN Payments p ON p.Id = a.PaymentId
                              WHERE p.TenantId = @Tenant AND ISNULL(a.MpesaReceiptNumber, '') = '');

PRINT '--- 5. QA-1 January 2027 totals against its lines';
SELECT p.Amount, p.AmountPaid, p.Balance, p.PaymentStatus,
       (SELECT SUM(a.AmountApplied) FROM PaymentApplications a WHERE a.PaymentId = p.Id) AS SumOfLines,
       ISNULL(p.PointsApplied, 0) AS PointsApplied
FROM Payments p WHERE p.TenantId = @Tenant AND p.Year = 2027 AND p.Month = 1;
