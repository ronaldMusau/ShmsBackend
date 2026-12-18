-- F4 pre-check: run BEFORE "dotnet ef database update". Every result must be 0 rows / 0.
-- If any row comes back, send it to Claude before applying the migration.

SELECT 'Rent: prompt with 2+ attempts' AS Problem, CheckoutRequestId, COUNT(*) AS N
FROM PaymentCheckoutAttempts GROUP BY CheckoutRequestId HAVING COUNT(*) > 1
UNION ALL
SELECT 'Complaint: prompt with 2+ attempts', CheckoutRequestId, COUNT(*)
FROM ComplaintCheckoutAttempts GROUP BY CheckoutRequestId HAVING COUNT(*) > 1
UNION ALL
SELECT 'Vacate: prompt with 2+ attempts', CheckoutRequestId, COUNT(*)
FROM VacateCheckoutAttempts GROUP BY CheckoutRequestId HAVING COUNT(*) > 1
UNION ALL
SELECT 'Complaint: receipt used twice', MpesaReceiptNumber, COUNT(*)
FROM ComplaintCheckoutAttempts WHERE MpesaReceiptNumber IS NOT NULL AND MpesaReceiptNumber <> ''
GROUP BY MpesaReceiptNumber HAVING COUNT(*) > 1
UNION ALL
SELECT 'Vacate: receipt used twice', MpesaReceiptNumber, COUNT(*)
FROM VacateCheckoutAttempts WHERE MpesaReceiptNumber IS NOT NULL AND MpesaReceiptNumber <> ''
GROUP BY MpesaReceiptNumber HAVING COUNT(*) > 1
UNION ALL
SELECT 'Too long for the new column sizes', 'Vacate prompt ids over 100 / receipts over 20',
       (SELECT COUNT(*) FROM VacateCheckoutAttempts WHERE LEN(CheckoutRequestId) > 100 OR LEN(MpesaReceiptNumber) > 20)
     + (SELECT COUNT(*) FROM ComplaintCheckoutAttempts WHERE LEN(MpesaReceiptNumber) > 20);
