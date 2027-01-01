CREATE TABLE customers (
    id    INT AUTO_INCREMENT PRIMARY KEY,
    name  VARCHAR(100) NOT NULL,
    email VARCHAR(200) NOT NULL
);

CREATE TABLE products (
    id    INT AUTO_INCREMENT PRIMARY KEY,
    name  VARCHAR(100) NOT NULL,
    price DECIMAL(10, 2) NOT NULL
);

CREATE TABLE orders (
    id          INT AUTO_INCREMENT PRIMARY KEY,
    customer_id INT NOT NULL,
    region      VARCHAR(20) NOT NULL,
    status      VARCHAR(20) NOT NULL,
    FOREIGN KEY (customer_id) REFERENCES customers(id)
);

CREATE TABLE order_items (
    id         INT AUTO_INCREMENT PRIMARY KEY,
    order_id   INT NOT NULL,
    product_id INT NOT NULL,
    quantity   INT NOT NULL,
    FOREIGN KEY (order_id) REFERENCES orders(id),
    FOREIGN KEY (product_id) REFERENCES products(id)
);

INSERT INTO customers (name, email) VALUES
    ('Ada Park', 'ada@example.com'), ('Ben Ortiz', 'ben@example.com'), ('Chloe Webb', 'chloe@example.com');
INSERT INTO products (name, price) VALUES
    ('Trail tent', 249.00), ('Camp stove', 64.50), ('Headlamp', 32.00);
INSERT INTO orders (customer_id, region, status) VALUES
    (1, 'west', 'open'), (2, 'east', 'shipped'), (3, 'west', 'shipped'), (1, 'west', 'open'), (2, 'east', 'open');
INSERT INTO order_items (order_id, product_id, quantity) VALUES
    (1, 1, 1), (1, 3, 2), (2, 2, 1), (3, 3, 1), (4, 2, 1), (5, 1, 1), (5, 2, 2);
