-- G5: files to a whole group on a group server go through it (docs/23-group-server.md §5.4).
-- ServerId: the group server the offer goes to, or came from; NULL: straight between the two devices.
ALTER TABLE Offers ADD COLUMN ServerId TEXT;
-- Why the group server did not take it (an API error code).
ALTER TABLE Offers ADD COLUMN Error TEXT;
ALTER TABLE InboxOffers ADD COLUMN ServerId TEXT;
-- For a recall of an offer that members get through the server: when the offer was made, which is signed with it.
ALTER TABLE ChatGroupRecalls ADD COLUMN SentAt INTEGER NOT NULL DEFAULT 0;

-- ───── On the group server ─────
-- State: uploading | kept | gone (expired, taken back; the row stays a while so the author sending it again is told).
-- ExpiresAt: when its files go. Body: the author's signed list, as members get it.
CREATE TABLE ServerOffers (
  OfferId    TEXT PRIMARY KEY,
  GroupId    TEXT NOT NULL,
  AuthorId   TEXT NOT NULL,
  TotalBytes INTEGER NOT NULL,
  State      TEXT NOT NULL,
  CreatedAt  INTEGER NOT NULL,
  ExpiresAt  INTEGER NOT NULL,
  Body       TEXT
);
CREATE INDEX IX_ServerOffers_Group ON ServerOffers (GroupId, State);

-- Place names the file on disk. Sha256: of what is here, once all of it is.
CREATE TABLE ServerOfferFiles (
  OfferId      TEXT NOT NULL REFERENCES ServerOffers(OfferId) ON DELETE CASCADE,
  FileId       TEXT NOT NULL,
  Place        INTEGER NOT NULL,
  RelativePath TEXT NOT NULL,
  Size         INTEGER NOT NULL,
  Sha256       TEXT,
  PRIMARY KEY (OfferId, FileId)
);
