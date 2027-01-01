-- QA explorer for the explorer-page tests (#14 #15 #16 portal, #17 app). TEST DATABASE ONLY.
-- Login: qa-explorer@shms-test.invalid / TestTenant123!  (app PIN 2580 when asked)
-- Gives:
--   * a closed viewing rated 4 stars, no interest sent yet   -> "I'm Interested" shows; send it, reload, it must stay gone
--   * a closed viewing rated 5 stars, interest already sent  -> "I'm Interested" must not show
--   * an accepted viewing next week                          -> opens on its own in the app (#17)
--   * reactions: Liked + comment on house A, Disliked + bookmark on house B -> each reaction filter shows one house
-- Safe to run again: it does nothing if the explorer already exists.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @ExplorerId uniqueidentifier = '7E570000-0000-0000-0005-000000000E01';
DECLARE @AgentId    uniqueidentifier = '7E570000-0000-0000-0011-000000000001'; -- test-agent@shms-test.invalid
DECLARE @PasswordHash nvarchar(255) = '$2a$11$O5VcFJfBdUln78vNWTQID.9Mo.53528tvXMjqNeQ3ctqZqBmsmEwW'; -- TestTenant123!
DECLARE @Now datetime2 = SYSUTCDATETIME();

IF EXISTS (SELECT 1 FROM PortalUsers WHERE Id = @ExplorerId OR Email = 'qa-explorer@shms-test.invalid')
BEGIN
    PRINT 'qa-explorer already exists, nothing changed.';
    RETURN;
END

-- Vacant houses that show on the public listing, on flats the test agent covers. Two are enough:
-- the upcoming viewing reuses house A when there is no third house.
DECLARE @Houses TABLE (N int IDENTITY(1,1), HouseId uniqueidentifier, Label nvarchar(200));
INSERT INTO @Houses (HouseId, Label)
SELECT TOP 3 h.Id, f.FlatName + N' / ' + h.HouseNumber
FROM Houses h
JOIN Flats f ON f.Id = h.FlatId AND f.IsDeleted = 0
JOIN AgentFlats af ON af.FlatId = f.Id AND af.AgentId = @AgentId
WHERE h.IsDeleted = 0 AND h.IsListingHidden = 0 AND h.OccupancyStatus = 'Vacant'  -- stored as text
ORDER BY f.FlatName, h.HouseNumber;

IF (SELECT COUNT(*) FROM @Houses) < 2
BEGIN
    PRINT 'Fewer than 2 vacant listed houses on the test agent''s flats. Nothing changed.';
    SELECT * FROM @Houses;
    RETURN;
END

DECLARE @A uniqueidentifier = (SELECT HouseId FROM @Houses WHERE N = 1);
DECLARE @B uniqueidentifier = (SELECT HouseId FROM @Houses WHERE N = 2);
DECLARE @C uniqueidentifier = ISNULL((SELECT HouseId FROM @Houses WHERE N = 3), @A);
DECLARE @S1 uniqueidentifier = '7E570000-0000-0000-0006-000000000E01';
DECLARE @S2 uniqueidentifier = '7E570000-0000-0000-0006-000000000E02';
DECLARE @S3 uniqueidentifier = '7E570000-0000-0000-0006-000000000E03';

BEGIN TRAN;

INSERT INTO PortalUsers (Id, Email, PasswordHash, FirstName, LastName, PhoneNumber,
                         IsActive, IsEmailVerified, PortalUserType, CreatedAt, UpdatedAt)
VALUES (@ExplorerId, 'qa-explorer@shms-test.invalid', @PasswordHash, 'QA', 'Explorer', '254700000301', 1, 1, 3, @Now, @Now);
INSERT INTO Explorers (Id) VALUES (@ExplorerId);

-- Viewings (newest first in the list: S3, S2, S1)
INSERT INTO ListingViewingSessions (Id, HouseId, ExplorerId, AgentId, ScheduledAt, Status, ClosedAt, ClosingComment, AgentRating,
                                    RescheduleCount, CreatedAt, UpdatedAt)
VALUES
 (@S1, @A, @ExplorerId, @AgentId, DATEADD(day, -10, @Now), 'Closed', DATEADD(day, -10, @Now), N'Good viewing (test).', 4, 0, DATEADD(day, -12, @Now), DATEADD(day, -10, @Now)),
 (@S2, @B, @ExplorerId, @AgentId, DATEADD(day, -6, @Now),  'Closed', DATEADD(day, -6, @Now),  N'Liked it (test).',     5, 0, DATEADD(day, -8, @Now),  DATEADD(day, -6, @Now)),
 (@S3, @C, @ExplorerId, @AgentId, DATEADD(day, 7, @Now),   'Accepted', NULL, NULL, NULL, 0, DATEADD(day, -1, @Now), DATEADD(day, -1, @Now));

-- Interest already sent after viewing S2
INSERT INTO ExplorerInterests (Id, ExplorerId, HouseId, SessionId, Status, CreatedAt)
VALUES (NEWID(), @ExplorerId, @B, @S2, 'Pending', DATEADD(day, -6, @Now));

-- Reactions
INSERT INTO HouseListingLikes (Id, HouseId, ExplorerId, IsLike, CreatedAt, UpdatedAt)
VALUES (NEWID(), @A, @ExplorerId, 1, @Now, @Now),
       (NEWID(), @B, @ExplorerId, 0, @Now, @Now);
INSERT INTO HouseListingComments (Id, HouseId, ExplorerId, CommenterName, Comment, IsHidden, CreatedAt)
VALUES (NEWID(), @A, @ExplorerId, N'QA Explorer', N'Nice and quiet (test comment).', 0, @Now);
INSERT INTO HouseListingBookmarks (Id, HouseId, ExplorerId, CreatedAt)
VALUES (NEWID(), @B, @ExplorerId, @Now);

COMMIT;

SELECT N, Label,
       CASE N WHEN 1 THEN 'Closed 4 stars, no interest; Liked + comment' + CASE WHEN @C = @A THEN '; also the accepted viewing in 7 days' ELSE '' END
              WHEN 2 THEN 'Closed 5 stars, interest sent; Disliked + bookmark'
              ELSE 'Accepted viewing in 7 days' END AS UsedFor
FROM @Houses ORDER BY N;
SELECT 'qa-explorer@shms-test.invalid created' AS Result;
