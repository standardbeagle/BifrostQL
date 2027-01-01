CREATE TABLE customers (
    id    INT IDENTITY PRIMARY KEY,
    name  NVARCHAR(100) NOT NULL,
    email NVARCHAR(200) NOT NULL
);
CREATE TABLE products (
    id    INT IDENTITY PRIMARY KEY,
    name  NVARCHAR(100) NOT NULL,
    price DECIMAL(10, 2) NOT NULL
);
CREATE TABLE orders (
    id          INT IDENTITY PRIMARY KEY,
    customer_id INT NOT NULL REFERENCES customers(id),
    region      NVARCHAR(20) NOT NULL,
    status      NVARCHAR(20) NOT NULL,
    ordered_at  DATE NOT NULL
);
CREATE TABLE order_items (
    id         INT IDENTITY PRIMARY KEY,
    order_id   INT NOT NULL REFERENCES orders(id),
    product_id INT NOT NULL REFERENCES products(id),
    quantity   INT NOT NULL
);
INSERT INTO customers (name, email) VALUES
    ('Ada Park', 'ada@example.com'), ('Ben Ortiz', 'ben@example.com'), ('Chloe Webb', 'chloe@example.com'),
    ('Dev Nair', 'dev@example.com'), ('Eli Moss', 'eli@example.com'), ('Fay Lund', 'fay@example.com');
INSERT INTO products (name, price) VALUES
    ('Trail tent', 249.00), ('Camp stove', 64.50), ('Headlamp', 32.00),
    ('Sleeping bag', 89.00), ('Water filter', 45.00), ('Trekking poles', 58.00);
-- 240 orders, one every three days from 2025-01-05
WITH n AS (SELECT TOP 240 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
INSERT INTO orders (customer_id, region, status, ordered_at)
SELECT 1 + ((n * 7 + n / 5) % 6),
       CASE WHEN n % 10 < 4 THEN 'west' WHEN n % 10 < 7 THEN 'east' WHEN n % 10 < 9 THEN 'north' ELSE 'south' END,
       CASE WHEN n % 11 = 0 THEN 'cancelled' WHEN n % 3 = 0 THEN 'open' ELSE 'shipped' END,
       DATEADD(day, (n - 1) * 3, CAST('2025-01-05' AS DATE))
FROM n ORDER BY n;
INSERT INTO order_items (order_id, product_id, quantity)
SELECT o.id, 1 + ((o.id + k.k * 2) % 6), 1 + ((o.id * k.k) % 4)
FROM orders o CROSS JOIN (VALUES (1), (2), (3)) k(k)
WHERE k.k <= 1 + (o.id % 3)
ORDER BY o.id, k.k;
