-- The quickstart's shop with two warehouses and the accounts that sign in.
-- The stage writes the password hashes.
ALTER TABLE orders ADD tenant_id VARCHAR(128) NOT NULL DEFAULT 'north', updated_by NVARCHAR(100) NULL;
GO
UPDATE orders SET tenant_id = 'south' WHERE id IN (2, 5);
CREATE TABLE app_users (
    id INT PRIMARY KEY, email VARCHAR(256) NOT NULL UNIQUE, display_name VARCHAR(256),
    password_hash VARCHAR(512) NOT NULL, tenant_id VARCHAR(128), roles VARCHAR(1024));
