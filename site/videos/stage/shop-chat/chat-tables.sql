CREATE TABLE conversations (
    id        INT IDENTITY PRIMARY KEY,
    tenant_id NVARCHAR(64) NOT NULL,
    title     NVARCHAR(256) NULL
);

CREATE TABLE messages (
    id              INT IDENTITY PRIMARY KEY,
    tenant_id       NVARCHAR(64) NOT NULL,
    conversation_id INT NOT NULL REFERENCES conversations(id),
    role            NVARCHAR(16) NOT NULL,
    content         NVARCHAR(MAX) NULL,
    created_at      DATETIME2 NOT NULL
);
