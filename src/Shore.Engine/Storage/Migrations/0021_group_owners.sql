-- Groups on a group server (docs/23-group-server.md §5.2): who manages them, the owner first, then co-owners,
-- separated by spaces. NULL for a group its Host manages.
ALTER TABLE Groups ADD COLUMN Owners TEXT;

-- On a group server: every command its owners signed, kept as the record of who did what. IssuedAt only goes up for
-- each owner of each group, so a command cannot be played again.
CREATE TABLE GroupCommands (
  GroupId    TEXT NOT NULL,
  AuthorId   TEXT NOT NULL,
  Kind       TEXT NOT NULL,
  Target     TEXT,
  Text       TEXT,
  IssuedAt   INTEGER NOT NULL,
  AuthorKey  BLOB NOT NULL,
  Sig        BLOB NOT NULL,
  ReceivedAt INTEGER NOT NULL
);

CREATE INDEX IX_GroupCommands_Author ON GroupCommands (GroupId, AuthorId, IssuedAt);
