-- On top of the quickstart film's shop.sql: a file column on three tables. The
-- column holds a pointer to the file; the file itself is on disk.
ALTER TABLE orders ADD invoice NVARCHAR(MAX) NULL;
ALTER TABLE products ADD photo NVARCHAR(MAX) NULL;
CREATE TABLE product_manuals (
    id         INT IDENTITY PRIMARY KEY,
    product_id INT NOT NULL REFERENCES products(id),
    title      NVARCHAR(100) NOT NULL,
    manual     NVARCHAR(MAX) NULL
);
INSERT INTO product_manuals (product_id, title) VALUES (1, 'Trail tent setup'), (2, 'Camp stove safety');
GO
