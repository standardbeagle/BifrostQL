-- Two columns for the soft delete, a version for safe undo, and the two tables
-- the undo window keeps its change sets in.
ALTER TABLE products ADD deleted_at DATETIME2 NULL, deleted_by NVARCHAR(100) NULL, version INT NOT NULL DEFAULT 1;
CREATE TABLE dbo.change_sets (
  id BIGINT IDENTITY(1,1) PRIMARY KEY, state NVARCHAR(32) NOT NULL, undo_window_expires_at DATETIME2 NOT NULL,
  requester NVARCHAR(256) NULL, tenant NVARCHAR(128) NULL, tables NVARCHAR(MAX) NOT NULL,
  created_at DATETIME2 NOT NULL, applied_at DATETIME2 NULL, reversed_at DATETIME2 NULL
);
CREATE TABLE dbo.change_set_deltas (
  id BIGINT IDENTITY(1,1) PRIMARY KEY, change_set_id BIGINT NOT NULL REFERENCES dbo.change_sets (id),
  [table] NVARCHAR(256) NOT NULL, pk NVARCHAR(MAX) NOT NULL, op NVARCHAR(16) NOT NULL, inverse_op NVARCHAR(16) NOT NULL,
  before_image NVARCHAR(MAX) NULL, after_image NVARCHAR(MAX) NULL, created_at DATETIME2 NOT NULL
);
