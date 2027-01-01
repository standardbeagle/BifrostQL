-- The shop with 1,200 customers and 5,000 orders. Run it in an empty SQL Server database.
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
    total       DECIMAL(10, 2) NOT NULL,
    ordered_at  DATE NOT NULL,
    note        NVARCHAR(100) NULL
);
CREATE TABLE order_items (
    id         INT IDENTITY PRIMARY KEY,
    order_id   INT NOT NULL REFERENCES orders(id),
    product_id INT NOT NULL REFERENCES products(id),
    quantity   INT NOT NULL
);
GO
INSERT INTO customers (name, email) VALUES
    ('Ada Park', 'ada@example.com'), ('Ben Ortiz', 'ben@example.com'), ('Chloe Webb', 'chloe@example.com');
WITH n AS (SELECT TOP (1197) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) + 3 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT INTO customers (name, email) SELECT CONCAT('Customer ', i), CONCAT('c', i, '@example.com') FROM n ORDER BY i;
INSERT INTO products (name, price) VALUES
    ('Trail tent', 249.00), ('Camp stove', 64.50), ('Headlamp', 32.00);
-- orders 1..5000: customers cycle through all 1200; 3 statuses; 4 regions
WITH n AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT INTO orders (customer_id, region, status, total, ordered_at, note)
SELECT (i - 1) % 1200 + 1,
       CHOOSE(i % 4 + 1, 'west', 'east', 'north', 'south'),
       CASE WHEN i % 10 = 0 THEN 'cancelled' WHEN i % 3 = 0 THEN 'open' ELSE 'shipped' END,
       CAST((i * 37 % 990) + 10.50 AS DECIMAL(10,2)),
       DATEADD(day, (i - 1) % 365, '2026-01-01'),
       CASE i WHEN 1 THEN '=SUM(A1)' WHEN 2 THEN '-5+cmd' WHEN 3 THEN 'Ring, "twice"' WHEN 4 THEN '' WHEN 5 THEN 'leave at the gate' ELSE NULL END
FROM n ORDER BY i;
WITH n AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT INTO order_items (order_id, product_id, quantity)
SELECT (i - 1) % 5000 + 1, i % 3 + 1, i % 4 + 1 FROM n ORDER BY i;
GO
