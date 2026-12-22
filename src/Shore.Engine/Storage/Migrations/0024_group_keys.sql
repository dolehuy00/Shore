-- G7a: groups on a group server whose content only members can read (docs/24-group-e2e.md).
-- Never goes back to 0 on a member, whatever the server says.
ALTER TABLE Groups ADD COLUMN Encrypted INTEGER NOT NULL DEFAULT 0;

-- In such a group the commands follow each other: Seq is the place, from 0, and Prev the hash of the one before.
-- Members keep them too, so the server cannot take one back.
ALTER TABLE GroupCommands ADD COLUMN Seq INTEGER;
ALTER TABLE GroupCommands ADD COLUMN Prev TEXT;
CREATE UNIQUE INDEX IX_GroupCommands_Seq ON GroupCommands (GroupId, Seq) WHERE Seq IS NOT NULL;

-- ───── On the group server ─────
-- Record: JSON as members get it, without the wraps.
CREATE TABLE GroupEpochs (
  GroupId TEXT NOT NULL, Epoch INTEGER NOT NULL, Record TEXT NOT NULL,
  PRIMARY KEY (GroupId, Epoch)
);

-- The group key of an epoch, sealed for one member's encryption key: the one made at CardAt.
CREATE TABLE GroupKeyWraps (
  GroupId TEXT NOT NULL, Epoch INTEGER NOT NULL, DeviceId TEXT NOT NULL,
  CardAt INTEGER NOT NULL, Ephemeral BLOB NOT NULL, Sealed BLOB NOT NULL,
  PRIMARY KEY (GroupId, Epoch, DeviceId)
);

-- The newest key card of each member, and of who asks to join.
CREATE TABLE GroupKeyCards (
  GroupId TEXT NOT NULL, DeviceId TEXT NOT NULL, CreatedAt INTEGER NOT NULL, Card TEXT NOT NULL,
  PRIMARY KEY (GroupId, DeviceId)
);
