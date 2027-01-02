-- When an account was closed or deleted, and a customer who signed up and
-- never ordered.
ALTER TABLE customers ADD closed_at DATETIME2 NULL, deleted_at DATETIME2 NULL, deleted_by NVARCHAR(100) NULL;
GO
INSERT INTO customers (name, email) VALUES ('Finn Moss', 'finn@example.com');
