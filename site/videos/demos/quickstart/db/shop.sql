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
    status      NVARCHAR(20) NOT NULL
);

CREATE TABLE order_items (
    id         INT IDENTITY PRIMARY KEY,
    order_id   INT NOT NULL REFERENCES orders(id),
    product_id INT NOT NULL REFERENCES products(id),
    quantity   INT NOT NULL
);

INSERT INTO customers (name, email) VALUES
    ('Ada Park', 'ada@example.com'), ('Ben Ortiz', 'ben@example.com'), ('Chloe Webb', 'chloe@example.com');
INSERT INTO products (name, price) VALUES
    ('Trail tent', 249.00), ('Camp stove', 64.50), ('Headlamp', 32.00);
INSERT INTO orders (customer_id, region, status) VALUES
    (1, 'west', 'open'), (2, 'east', 'shipped'), (3, 'west', 'shipped'), (1, 'west', 'open'), (2, 'east', 'open');
INSERT INTO order_items (order_id, product_id, quantity) VALUES
    (1, 1, 1), (1, 3, 2), (2, 2, 1), (3, 3, 1), (4, 2, 1), (5, 1, 1), (5, 2, 2);
