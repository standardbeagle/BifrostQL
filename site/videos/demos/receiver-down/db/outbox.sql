CREATE TABLE dbo.__outbox (
    id             BIGINT IDENTITY(1,1) PRIMARY KEY,
    aggregate      NVARCHAR(256)   NOT NULL,
    op             NVARCHAR(16)     NOT NULL,
    payload        NVARCHAR(MAX)    NOT NULL,
    tenant         NVARCHAR(128)    NULL,
    created_at     DATETIME2        NOT NULL DEFAULT SYSUTCDATETIME(),
    dispatched_at  DATETIME2        NULL,
    attempts       INT              NOT NULL DEFAULT 0,
    dead           BIT              NOT NULL DEFAULT 0,
    -- Optional: needed only when several hosts run the dispatcher.
    claimed_by     NVARCHAR(64)     NULL,
    claimed_until  DATETIME2        NULL
);
-- Drain index: undelivered, non-dead rows in write order.
CREATE INDEX IX___outbox_undispatched ON dbo.__outbox (id) WHERE dispatched_at IS NULL AND dead = 0;
