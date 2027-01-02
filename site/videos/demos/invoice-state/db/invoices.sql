CREATE TABLE customers (
    id   INT IDENTITY PRIMARY KEY,
    name NVARCHAR(100) NOT NULL
);

CREATE TABLE invoices (
    id          INT IDENTITY PRIMARY KEY,
    customer_id INT NOT NULL REFERENCES customers(id),
    number      NVARCHAR(20) NOT NULL,
    total       DECIMAL(10, 2) NOT NULL,
    status      NVARCHAR(20) NOT NULL DEFAULT 'draft'
);

INSERT INTO customers (name) VALUES ('Ada Park'), ('Ben Ortiz'), ('Chloe Webb');
INSERT INTO invoices (customer_id, number, total, status) VALUES
    (1, 'INV-1001', 313.00, 'paid'), (2, 'INV-1002', 64.50, 'sent'),
    (3, 'INV-1003', 32.00, 'sent'), (1, 'INV-1004', 249.00, 'draft');
