-- The quickstart shop a few years on: 15 tables. Run ../../quickstart/db/shop.sql first.
CREATE TABLE staff (
    id         INT IDENTITY PRIMARY KEY,
    name       NVARCHAR(100) NOT NULL,
    manager_id INT NULL REFERENCES staff(id)
);

CREATE TABLE addresses (
    id          INT IDENTITY PRIMARY KEY,
    customer_id INT NOT NULL REFERENCES customers(id),
    street      NVARCHAR(200) NOT NULL,
    city        NVARCHAR(100) NOT NULL
);

CREATE TABLE warehouses (
    id   INT IDENTITY PRIMARY KEY,
    city NVARCHAR(100) NOT NULL
);

CREATE TABLE stock (
    id           INT IDENTITY PRIMARY KEY,
    product_id   INT NOT NULL REFERENCES products(id),
    warehouse_id INT NOT NULL REFERENCES warehouses(id),
    quantity     INT NOT NULL
);

CREATE TABLE shipments (
    id           INT IDENTITY PRIMARY KEY,
    order_id     INT NOT NULL REFERENCES orders(id),
    warehouse_id INT NOT NULL REFERENCES warehouses(id),
    shipped_on   DATE NOT NULL
);

CREATE TABLE payments (
    id       INT IDENTITY PRIMARY KEY,
    order_id INT NOT NULL REFERENCES orders(id),
    amount   DECIMAL(10, 2) NOT NULL
);

CREATE TABLE returns (
    id            INT IDENTITY PRIMARY KEY,
    order_item_id INT NOT NULL REFERENCES order_items(id),
    reason        NVARCHAR(200) NOT NULL
);

CREATE TABLE reviews (
    id          INT IDENTITY PRIMARY KEY,
    product_id  INT NOT NULL REFERENCES products(id),
    customer_id INT NOT NULL REFERENCES customers(id),
    stars       INT NOT NULL
);

CREATE TABLE tags (
    id   INT IDENTITY PRIMARY KEY,
    name NVARCHAR(50) NOT NULL
);

CREATE TABLE product_tags (
    product_id INT NOT NULL REFERENCES products(id),
    tag_id     INT NOT NULL REFERENCES tags(id),
    PRIMARY KEY (product_id, tag_id)
);

-- Nobody declared this foreign key: BifrostQL links it by its name.
CREATE TABLE order_notes (
    id       INT IDENTITY PRIMARY KEY,
    order_id INT NOT NULL,
    note     NVARCHAR(200) NOT NULL
);

INSERT INTO staff (name, manager_id) VALUES ('Sam Reed', NULL), ('Dana Cole', 1), ('Priya Shah', 1);
INSERT INTO addresses (customer_id, street, city) VALUES
    (1, '14 Mill Lane', 'Portland'), (2, '9 Harbor Street', 'Boston'), (3, '27 Ridge Road', 'Seattle');
INSERT INTO warehouses (city) VALUES ('Portland'), ('Boston');
INSERT INTO stock (product_id, warehouse_id, quantity) VALUES (1, 1, 12), (2, 1, 30), (3, 1, 44), (1, 2, 5), (2, 2, 18);
INSERT INTO shipments (order_id, warehouse_id, shipped_on) VALUES (2, 2, '2026-05-04'), (3, 1, '2026-05-06');
INSERT INTO payments (order_id, amount) VALUES (1, 313.00), (2, 64.50), (3, 32.00), (4, 64.50), (5, 378.00);
INSERT INTO returns (order_item_id, reason) VALUES (3, 'The burner arrived dented');
INSERT INTO reviews (product_id, customer_id, stars) VALUES (1, 1, 5), (2, 2, 3), (3, 3, 4);
INSERT INTO tags (name) VALUES ('camping'), ('cooking'), ('light');
INSERT INTO product_tags (product_id, tag_id) VALUES (1, 1), (2, 1), (2, 2), (3, 3);
INSERT INTO order_notes (order_id, note) VALUES (2, 'Customer asked for a refund');
