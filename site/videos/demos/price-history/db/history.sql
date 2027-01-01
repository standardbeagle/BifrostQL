-- The table BifrostQL's change history writes to.
CREATE TABLE dbo.__history (
  id BIGINT IDENTITY(1,1) PRIMARY KEY,
  entity NVARCHAR(256) NOT NULL,
  entity_id NVARCHAR(256) NOT NULL,
  op NVARCHAR(16) NOT NULL,
  actor NVARCHAR(256) NULL,
  changed_at DATETIME2 NOT NULL,
  before NVARCHAR(MAX) NULL,
  after NVARCHAR(MAX) NULL,
  changed_columns NVARCHAR(MAX) NULL
);
CREATE INDEX IX___history_entity ON dbo.__history (entity, entity_id, id DESC);
