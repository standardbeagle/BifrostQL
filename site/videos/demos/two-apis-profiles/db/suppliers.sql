-- What the shop pays, and whom: the back office's side of the products.
CREATE TABLE suppliers (id INT IDENTITY PRIMARY KEY, name NVARCHAR(100) NOT NULL, contact_mail NVARCHAR(200) NOT NULL);
INSERT INTO suppliers (name, contact_mail) VALUES
  ('Northwind Canvas', 'sales@northwind.example'), ('Ember Metalworks', 'orders@ember.example');
GO
ALTER TABLE products ADD cost DECIMAL(10, 2) NOT NULL DEFAULT 0, supplier_id INT NOT NULL DEFAULT 1 REFERENCES suppliers(id);
GO
UPDATE products SET cost = CASE id WHEN 1 THEN 131.00 WHEN 2 THEN 28.75 ELSE 11.20 END, supplier_id = CASE id WHEN 1 THEN 1 ELSE 2 END;
