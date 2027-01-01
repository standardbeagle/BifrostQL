-- The version number, and the store tables of the undo and history pages.
ALTER TABLE orders ADD version INT NOT NULL DEFAULT 1;

CREATE TABLE dbo.change_sets (
    id                     BIGINT IDENTITY(1,1) PRIMARY KEY,
    state                  NVARCHAR(32)  NOT NULL,
    undo_window_expires_at DATETIME2     NOT NULL,
    requester              NVARCHAR(256) NULL,
    tenant                 NVARCHAR(128) NULL,
    tables                 NVARCHAR(MAX) NOT NULL,
    created_at             DATETIME2     NOT NULL,
    applied_at             DATETIME2     NULL,
    reversed_at            DATETIME2     NULL
);
CREATE INDEX IX_change_sets_held_expiry
    ON dbo.change_sets (state, undo_window_expires_at, id);
CREATE INDEX IX_change_sets_held_tenant
    ON dbo.change_sets (state, tenant);

CREATE TABLE dbo.change_set_deltas (
    id            BIGINT IDENTITY(1,1) PRIMARY KEY,
    change_set_id BIGINT        NOT NULL REFERENCES dbo.change_sets (id),
    [table]       NVARCHAR(256) NOT NULL,
    pk            NVARCHAR(MAX) NOT NULL,
    op            NVARCHAR(16)  NOT NULL,
    inverse_op    NVARCHAR(16)  NOT NULL,
    before_image  NVARCHAR(MAX) NULL,
    after_image   NVARCHAR(MAX) NULL,
    created_at    DATETIME2     NOT NULL
);
CREATE INDEX IX_change_set_deltas_change_set
    ON dbo.change_set_deltas (change_set_id, id DESC);

CREATE TABLE dbo.__history (
    id               BIGINT IDENTITY(1,1) PRIMARY KEY,
    entity           NVARCHAR(256)  NOT NULL,
    entity_id        NVARCHAR(512)  NOT NULL,
    op               NVARCHAR(16)   NOT NULL,
    actor            NVARCHAR(128)  NULL,
    changed_at       DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    before           NVARCHAR(MAX)  NULL,
    after            NVARCHAR(MAX)  NULL,
    changed_columns  NVARCHAR(MAX)  NULL
);
-- Trail lookup: one row's history, newest first.
CREATE INDEX IX___history_entity ON dbo.__history (entity, entity_id, id DESC);
