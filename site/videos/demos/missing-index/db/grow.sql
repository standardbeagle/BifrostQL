-- The quickstart's shop after some busy years: 20,000 customers, 1,000,005 orders, 2,000,007 order items.
-- Run it after quickstart/db/shop.sql. Ada Park (customer 1) ends up with 51 orders and 101 item rows.
SET NOCOUNT ON; SET XACT_ABORT ON;
SELECT TOP (1000000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i INTO #n FROM sys.all_columns a CROSS JOIN sys.all_columns b;
INSERT INTO customers (name, email)
SELECT CONCAT('Customer ', i + 3), CONCAT('c', i + 3, '@example.com') FROM #n WHERE i <= 19997 ORDER BY i;
INSERT INTO orders WITH (TABLOCK) (customer_id, region, status)
SELECT ABS(CHECKSUM(i * 7919)) % 20000 + 1, IIF(i % 2 = 0, 'west', 'east'), IIF(i % 9 = 0, 'open', 'shipped') FROM #n ORDER BY i;
INSERT INTO order_items WITH (TABLOCK) (order_id, product_id, quantity)
SELECT id, id % 3 + 1, id % 2 + 1 FROM orders WHERE id > 5
UNION ALL
SELECT id, (id + 1) % 3 + 1, 1 FROM orders WHERE id > 5;
GO
UPDATE STATISTICS orders; UPDATE STATISTICS order_items;
GO
