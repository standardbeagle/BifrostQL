-- Soft-delete columns for customers, and a table no rule names that also holds
-- an address.
ALTER TABLE customers ADD deleted_at DATETIME2 NULL, deleted_by NVARCHAR(100) NULL;
CREATE TABLE sessions (id INT IDENTITY PRIMARY KEY, customer_id INT NOT NULL, last_seen DATETIME2 NOT NULL, email NVARCHAR(200) NULL);
INSERT INTO sessions (customer_id, last_seen, email) VALUES (1, DATEADD(day, -40, SYSUTCDATETIME()), 'ada@example.com'), (2, SYSUTCDATETIME(), 'ben@example.com');
