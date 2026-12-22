-- G4: messages of groups on a group server go through it (docs/23-group-server.md §5.3).
-- Owners choose whether who joins later sees what was written before.
ALTER TABLE Groups ADD COLUMN NewFromJoin INTEGER NOT NULL DEFAULT 0;

-- ───── On a member ─────
-- ServerCursor: how far we have the server's log. ServerFloor: from where it could give it to us when we were behind that.
-- ReadSeq / ReadTold: how far we have read, and how far the server knows. LastNumber: the number of our newest message.
ALTER TABLE ChatGroups ADD COLUMN ServerCursor INTEGER NOT NULL DEFAULT 0;
ALTER TABLE ChatGroups ADD COLUMN ServerFloor INTEGER NOT NULL DEFAULT 0;
ALTER TABLE ChatGroups ADD COLUMN ReadSeq INTEGER NOT NULL DEFAULT 0;
ALTER TABLE ChatGroups ADD COLUMN ReadTold INTEGER NOT NULL DEFAULT 0;
ALTER TABLE ChatGroups ADD COLUMN LastNumber INTEGER NOT NULL DEFAULT 0;

-- Number: the author's own count of their messages in the group, signed (0: a P2P group, or not sent yet).
ALTER TABLE ChatGroupMessages ADD COLUMN Number INTEGER NOT NULL DEFAULT 0;
ALTER TABLE ChatGroupMessages ADD COLUMN ServerSeq INTEGER NOT NULL DEFAULT 0;

-- The newest number seen of each author, and the numbers skipped: messages the server did not give us.
CREATE TABLE ChatGroupNumbers (
  GroupId TEXT NOT NULL, AuthorId TEXT NOT NULL, Last INTEGER NOT NULL,
  PRIMARY KEY (GroupId, AuthorId)
);
CREATE TABLE ChatGroupMissing (
  GroupId TEXT NOT NULL, AuthorId TEXT NOT NULL, Number INTEGER NOT NULL, FoundAt INTEGER NOT NULL,
  PRIMARY KEY (GroupId, AuthorId, Number)
);

-- ───── On the group server ─────
-- LastSeq is kept here: a taken back newest message must not give its place to another. PurgedSeq: deleted up to there by age.
CREATE TABLE ServerChatGroups (
  GroupId TEXT PRIMARY KEY, LastSeq INTEGER NOT NULL, PurgedSeq INTEGER NOT NULL DEFAULT 0
);

-- Kind: message | edit | recall | reaction | delivered | read. TargetId: only for that member; NULL for all.
-- Body: JSON as it goes to members, without a voice message's Audio. UpTo: delivered / read up to that Seq.
CREATE TABLE ServerChatLog (
  GroupId   TEXT NOT NULL,
  Seq       INTEGER NOT NULL,
  Kind      TEXT NOT NULL,
  AuthorId  TEXT NOT NULL,
  TargetId  TEXT,
  MessageId TEXT,
  Body      TEXT,
  Audio     BLOB,
  UpTo      INTEGER,
  At        INTEGER NOT NULL,
  PRIMARY KEY (GroupId, Seq)
);
CREATE INDEX IX_ServerChatLog_Message ON ServerChatLog (GroupId, MessageId) WHERE MessageId IS NOT NULL;
CREATE INDEX IX_ServerChatLog_Target ON ServerChatLog (GroupId, TargetId, AuthorId, Kind) WHERE TargetId IS NOT NULL;

CREATE TABLE ServerChatAuthors (
  GroupId TEXT NOT NULL, AuthorId TEXT NOT NULL, Number INTEGER NOT NULL,
  PRIMARY KEY (GroupId, AuthorId)
);

-- FromSeq: the newest Seq when they joined. Fetched / ReadUpTo: what they have, and have read.
CREATE TABLE ServerChatMembers (
  GroupId TEXT NOT NULL, DeviceId TEXT NOT NULL,
  FromSeq INTEGER NOT NULL DEFAULT 0, Fetched INTEGER NOT NULL DEFAULT 0, ReadUpTo INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY (GroupId, DeviceId)
);
