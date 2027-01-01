ALTER TABLE products ADD video NVARCHAR(MAX) NULL;

CREATE TABLE file_uploads (
    token_hash    CHAR(64)      NOT NULL PRIMARY KEY,
    tenant        VARCHAR(100)  NOT NULL,
    caller        VARCHAR(100)  NOT NULL,
    table_name    VARCHAR(200)  NOT NULL,
    column_name   VARCHAR(200)  NOT NULL,
    file_key      VARCHAR(400)  NOT NULL,
    size          BIGINT        NOT NULL,
    content_type  VARCHAR(127)  NOT NULL,
    original_name NVARCHAR(255) NULL,
    created_at    DATETIME2     NOT NULL,
    expires_at    DATETIME2     NOT NULL,
    used_at       DATETIME2     NULL
);
CREATE INDEX ix_file_uploads_caller ON file_uploads (tenant, caller);
