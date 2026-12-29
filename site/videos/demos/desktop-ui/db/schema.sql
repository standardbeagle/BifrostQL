-- Larkspur: a garden-supply shop's order database. Customers place orders,
-- orders have lines, lines name products. Money is SQL Server MONEY, so the
-- editor's money formatting has real money columns to read.
CREATE TABLE dbo.Customer (
  CustomerId INT NOT NULL PRIMARY KEY,
  Name NVARCHAR(80) NOT NULL,
  City NVARCHAR(60) NOT NULL,
  CreditLimit MONEY NOT NULL
);

CREATE TABLE dbo.Product (
  ProductId INT NOT NULL PRIMARY KEY,
  Name NVARCHAR(80) NOT NULL,
  UnitPrice MONEY NOT NULL,
  InStock INT NOT NULL
);

CREATE TABLE dbo.SalesOrder (
  OrderId INT NOT NULL PRIMARY KEY,
  CustomerId INT NOT NULL REFERENCES dbo.Customer(CustomerId),
  OrderDate DATE NOT NULL,
  Status NVARCHAR(20) NOT NULL,
  Total MONEY NOT NULL,
  Channel NVARCHAR(10) NOT NULL
);

CREATE TABLE dbo.OrderLine (
  OrderLineId INT NOT NULL PRIMARY KEY,
  OrderId INT NOT NULL REFERENCES dbo.SalesOrder(OrderId),
  ProductId INT NOT NULL REFERENCES dbo.Product(ProductId),
  Qty INT NOT NULL,
  UnitPrice MONEY NOT NULL
);
GO

INSERT INTO dbo.Customer (CustomerId, Name, City, CreditLimit) VALUES
  (1, 'Hollis Garden Centre', 'Leeds', 25000), (2, 'Fernhill Landscapes', 'York', 18000),
  (3, 'Brackenridge Nursery', 'Harrogate', 12500), (4, 'Willowmere Estates', 'Ripon', 40000),
  (5, 'Copperbeech Florist', 'Selby', 6000), (6, 'Thornbury Allotments', 'Wakefield', 3500),
  (7, 'Meadowsweet Cafe', 'Otley', 2500), (8, 'Ashgrove School', 'Ilkley', 5000),
  (9, 'Kestrel Park Hotel', 'Skipton', 22000), (10, 'Primrose Lane Homes', 'Bradford', 15000),
  (11, 'Oakhurst Golf Club', 'Wetherby', 30000), (12, 'Bluebell Community Garden', 'Pudsey', 1500);

INSERT INTO dbo.Product (ProductId, Name, UnitPrice, InStock) VALUES
  (1, 'Peat-free compost 50 L', 8.99, 420), (2, 'Terracotta pot 30 cm', 14.50, 96),
  (3, 'Lavender Hidcote 2 L', 6.75, 210), (4, 'Galvanised watering can', 24.00, 38),
  (5, 'Raised bed kit 1.2 m', 89.00, 14), (6, 'Bark mulch 70 L', 7.25, 305),
  (7, 'Pruning shears', 19.95, 61), (8, 'Rose Gertrude Jekyll', 18.50, 44),
  (9, 'Drip irrigation kit', 64.00, 22), (10, 'Bird feeder station', 42.00, 17),
  (11, 'Seed tray set', 11.25, 130), (12, 'Hedge trimmer cordless', 149.00, 9),
  (13, 'Garden twine 250 m', 3.40, 520), (14, 'Fruit cage 2 x 2 m', 215.00, 6),
  (15, 'Wildflower seed mix 1 kg', 27.50, 73), (16, 'Oak planter large', 129.00, 11);
GO

-- 60 orders over the customers; 1 to 4 lines each from the product list. The status
-- shifts every 12 orders, so a pivot of channel (how the order came in) by status
-- fills every cell.
INSERT INTO dbo.SalesOrder (OrderId, CustomerId, OrderDate, Status, Total, Channel)
SELECT n, (n * 7) % 12 + 1, DATEADD(day, -(n * 3), CAST('2026-12-04' AS DATE)),
  CHOOSE((n + n / 12) % 4 + 1, 'Open', 'Packed', 'Shipped', 'Shipped'), 0, CHOOSE(n % 3 + 1, 'Web', 'Phone', 'Trade')
FROM (SELECT TOP 60 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) o;

INSERT INTO dbo.OrderLine (OrderLineId, OrderId, ProductId, Qty, UnitPrice)
SELECT ROW_NUMBER() OVER (ORDER BY o.OrderId, l.k), o.OrderId, p.ProductId, (o.OrderId * l.k) % 9 + 1, p.UnitPrice
FROM dbo.SalesOrder o
CROSS JOIN (VALUES (1), (2), (3), (4)) l(k)
JOIN dbo.Product p ON p.ProductId = (o.OrderId * 5 + l.k * 3) % 16 + 1
WHERE l.k <= o.OrderId % 4 + 1;

-- Each order's total is the sum of its lines.
UPDATE o SET Total = t.s
FROM dbo.SalesOrder o JOIN (SELECT OrderId, SUM(Qty * UnitPrice) AS s FROM dbo.OrderLine GROUP BY OrderId) t ON t.OrderId = o.OrderId;
GO
