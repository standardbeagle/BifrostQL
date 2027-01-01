-- A total on every order of the quickstart's shop, for sums in a report. Run ../../quickstart/db/shop.sql first.
ALTER TABLE orders ADD total DECIMAL(10, 2) NOT NULL DEFAULT 0;
GO
UPDATE o SET total = t.total
FROM orders o
JOIN (SELECT i.order_id, SUM(i.quantity * p.price) AS total
      FROM order_items i JOIN products p ON p.id = i.product_id
      GROUP BY i.order_id) t ON t.order_id = o.id;
