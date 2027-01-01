-- Gives each order line its order's region, so that a tenant filter can keep
-- people to their own lines too.
ALTER TABLE order_items ADD region NVARCHAR(20) NULL;
GO
UPDATE i SET region = o.region FROM order_items i JOIN orders o ON o.id = i.order_id;
ALTER TABLE order_items ALTER COLUMN region NVARCHAR(20) NOT NULL;
