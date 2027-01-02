-- A rule of the database's own.
ALTER TABLE order_items ADD CONSTRAINT quantity_positive CHECK (quantity > 0);
