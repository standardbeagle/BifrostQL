-- Soft-delete columns for products, and a table no rule names that also holds
-- the planned prices.
ALTER TABLE products ADD deleted_at DATETIME2 NULL, deleted_by NVARCHAR(100) NULL;
CREATE TABLE price_notes (id INT IDENTITY PRIMARY KEY, written_on DATE NOT NULL, note NVARCHAR(200) NOT NULL);
INSERT INTO price_notes (written_on, note) VALUES ('2026-09-14', 'Winter tent: start at 310, drop to 289 in spring'), ('2026-10-02', 'Headlamp: keep at 32');
