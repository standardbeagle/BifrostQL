-- On top of the quickstart film's shop.sql: what each order came to.
ALTER TABLE orders ADD total DECIMAL(10, 2) NOT NULL DEFAULT 0;
GO
UPDATE o SET total = (SELECT SUM(i.quantity * p.price) FROM order_items i JOIN products p ON p.id = i.product_id WHERE i.order_id = o.id) FROM orders o;
GO
