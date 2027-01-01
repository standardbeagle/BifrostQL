-- The quickstart's shop with what this film adds: what the shop paid for each
-- product, and who sold each order. Priya sold orders 2 and 5, Sam the rest.
ALTER TABLE products ADD cost DECIMAL(10, 2) NOT NULL DEFAULT 0;
ALTER TABLE orders ADD sales_rep NVARCHAR(50) NOT NULL DEFAULT 'sam';
GO
UPDATE products SET cost = CASE id WHEN 1 THEN 142.00 WHEN 2 THEN 31.20 ELSE 12.75 END;
UPDATE orders SET sales_rep = 'priya' WHERE id IN (2, 5);
