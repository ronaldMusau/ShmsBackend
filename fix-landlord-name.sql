-- Finding #8: a test landlord's name is typed "Lanlord". Shows the rows, corrects the spelling, shows them again.
SET NOCOUNT ON;

SELECT u.Id, u.FirstName, u.LastName, u.Email
FROM PortalUsers u JOIN Landlords l ON l.Id = u.Id
WHERE u.FirstName LIKE '%Lanlord%' OR u.LastName LIKE '%Lanlord%';

UPDATE u SET
    FirstName = REPLACE(u.FirstName, 'Lanlord', 'Landlord'),
    LastName  = REPLACE(u.LastName,  'Lanlord', 'Landlord')
FROM PortalUsers u JOIN Landlords l ON l.Id = u.Id
WHERE u.FirstName LIKE '%Lanlord%' OR u.LastName LIKE '%Lanlord%';
PRINT CONCAT('Landlord names corrected: ', @@ROWCOUNT);

SELECT u.Id, u.FirstName, u.LastName, u.Email
FROM PortalUsers u JOIN Landlords l ON l.Id = u.Id
WHERE u.FirstName LIKE '%Landlord%' OR u.LastName LIKE '%Landlord%';
