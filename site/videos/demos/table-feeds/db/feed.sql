-- On top of the quickstart film's shop.sql: what a product is and when it was published.
ALTER TABLE products ADD description NVARCHAR(400) NOT NULL DEFAULT '', published_at DATETIME2(0) NOT NULL DEFAULT '2026-12-01T09:00:00';
GO
UPDATE products SET published_at = DATEADD(day, id, '2026-12-01T09:00:00'),
    description = CASE id WHEN 1 THEN 'Two-person tent, 2.1 kg' WHEN 2 THEN 'Gas stove with a windshield' ELSE '300 lumens, USB charging' END;
GO
