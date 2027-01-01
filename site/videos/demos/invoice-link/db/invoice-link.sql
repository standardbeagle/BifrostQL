ALTER TABLE orders
  ADD link_token VARCHAR(64) NOT NULL
  CONSTRAINT df_orders_link_token
  DEFAULT CONVERT(VARCHAR(64), CRYPT_GEN_RANDOM(32), 2);
GO
CREATE UNIQUE INDEX orders_link_token ON orders (link_token);
GO
CREATE VIEW invoice_link
  (number, customer, total, token) AS
SELECT o.id, c.name,
       (SELECT SUM(i.quantity * p.price)
        FROM order_items i JOIN products p ON p.id = i.product_id
        WHERE i.order_id = o.id),
       o.link_token
FROM orders o JOIN customers c ON c.id = o.customer_id;
GO
CREATE VIEW invoice_link_items
  (id, product, quantity, price, amount, token) AS
SELECT i.id, p.name, i.quantity, p.price, i.quantity * p.price, o.link_token
FROM order_items i
JOIN orders o ON o.id = i.order_id
JOIN products p ON p.id = i.product_id;
GO
