-- On top of the quickstart film's shop.sql: when each order was placed, what it
-- came to, and a view that groups them (the Postgres port reads, SQL Server counts).
ALTER TABLE orders ADD placed_at DATETIME2(0) NULL, total DECIMAL(10, 2) NULL;
GO
UPDATE o SET total = (SELECT SUM(i.quantity * p.price) FROM order_items i JOIN products p ON p.id = i.product_id WHERE i.order_id = o.id) FROM orders o;
UPDATE orders SET placed_at = CASE id WHEN 1 THEN '2026-12-01T09:15:00' WHEN 2 THEN '2026-12-03T14:40:00'
    WHEN 3 THEN '2026-12-08T11:05:00' WHEN 4 THEN '2026-12-15T16:20:00' ELSE '2026-12-22T10:30:00' END;
ALTER TABLE orders ALTER COLUMN placed_at DATETIME2(0) NOT NULL;
ALTER TABLE orders ALTER COLUMN total DECIMAL(10, 2) NOT NULL;
GO
CREATE VIEW sales_by_status AS
SELECT region, status, COUNT(*) AS orders, SUM(total) AS sales
FROM dbo.orders
GROUP BY region, status;
GO
