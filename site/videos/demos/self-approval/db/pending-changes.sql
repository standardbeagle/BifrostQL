-- The queue table, as on the approval page.
CREATE TABLE dbo.pending_changes (
    id                BIGINT IDENTITY(1,1) PRIMARY KEY,
    [table]           NVARCHAR(256)        NOT NULL,
    op                NVARCHAR(16)         NOT NULL,
    intended_payload  NVARCHAR(MAX)        NOT NULL,
    requester         NVARCHAR(256)        NOT NULL,
    tenant            NVARCHAR(256)        NULL,
    requester_context NVARCHAR(MAX)        NOT NULL,
    state             NVARCHAR(32)         NOT NULL,
    approver          NVARCHAR(256)        NULL,
    decided_at        DATETIMEOFFSET       NULL,
    reason            NVARCHAR(MAX)        NULL
);

CREATE INDEX IX_pending_changes_tenant_state
    ON dbo.pending_changes (tenant, state, id);
