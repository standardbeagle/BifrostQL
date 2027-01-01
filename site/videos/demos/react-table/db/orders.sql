-- On top of the quickstart film's shop.sql: the region rule, and made-up orders
-- up to 5,000, spread over the same three customers.
ALTER TABLE orders ADD CONSTRAINT CK_orders_region CHECK (region IN ('west', 'east', 'north'));

WITH n AS (
    SELECT TOP (4995) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
    FROM sys.all_columns a CROSS JOIN sys.all_columns b
)
INSERT INTO orders (customer_id, region, status)
SELECT 1 + i % 3,
    CASE i % 2 WHEN 0 THEN 'west' ELSE 'east' END,
    CASE i % 4 WHEN 0 THEN 'open' WHEN 1 THEN 'paid' ELSE 'shipped' END
FROM n ORDER BY i;
