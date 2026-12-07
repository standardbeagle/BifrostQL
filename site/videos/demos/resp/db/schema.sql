-- Pantry: one SQL Server database behind two online grocers (tenants). The
-- storefronts read product rows by id, the shape a Redis cache usually holds.
CREATE TABLE dbo.Shop (
  ShopId INT NOT NULL PRIMARY KEY,
  Name NVARCHAR(80) NOT NULL
);

CREATE TABLE dbo.Product (
  ProductId INT NOT NULL PRIMARY KEY,
  ShopId INT NOT NULL REFERENCES dbo.Shop(ShopId),
  Sku NVARCHAR(20) NOT NULL,
  Name NVARCHAR(80) NOT NULL,
  Price DECIMAL(10,2) NOT NULL,
  Stock INT NOT NULL
);
GO

INSERT INTO dbo.Shop (ShopId, Name) VALUES (1, 'Larder & Co'), (2, 'Brightside Market');
GO

-- 20,000 products, alternating shops (odd ids are Larder & Co's), set-based.
INSERT INTO dbo.Product (ProductId, ShopId, Sku, Name, Price, Stock)
SELECT n, 2 - n % 2, CONCAT(CASE n % 2 WHEN 1 THEN 'LC-' ELSE 'BM-' END, 10000 + n),
  CONCAT(CHOOSE(n % 8 + 1, 'Rolled oats', 'Sourdough loaf', 'Olive oil', 'Basmati rice', 'Greek yogurt', 'Cold brew', 'Dark chocolate', 'Free-range eggs'),
         ' ', CHOOSE(n % 3 + 1, '500 g', '1 kg', 'family size')),
  CAST(1.5 + (n * 37 % 1200) / 100.0 AS DECIMAL(10,2)),
  n * 13 % 400
FROM (SELECT TOP 20000 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) p;
GO
