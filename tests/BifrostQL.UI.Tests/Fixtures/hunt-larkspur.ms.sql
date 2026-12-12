-- Hunt 2's SQL Server database (the bug hunt's bughunt.ms.sql, binary rows and bulk event rows cut).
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
  Total MONEY NOT NULL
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

-- 60 orders over the customers; 1 to 4 lines each from the product list.
INSERT INTO dbo.SalesOrder (OrderId, CustomerId, OrderDate, Status, Total)
SELECT n, (n * 7) % 12 + 1, DATEADD(day, -(n * 3), CAST('2026-12-04' AS DATE)),
  CHOOSE(n % 4 + 1, 'Open', 'Packed', 'Shipped', 'Shipped'), 0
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
CREATE SCHEMA sales;
GO
-- same table name in two schemas
CREATE TABLE sales.Customer (CustomerId INT NOT NULL PRIMARY KEY, Region NVARCHAR(40) NOT NULL, AccountCode VARCHAR(12) NULL);
INSERT INTO sales.Customer VALUES (1,N'North','AC-001'),(2,N'South',NULL),(3,N'East','AC-003');
GO
-- composite keys
CREATE TABLE dbo.Course (CourseCode VARCHAR(10) NOT NULL, Term SMALLINT NOT NULL, Title NVARCHAR(100) NOT NULL, PRIMARY KEY (CourseCode, Term));
CREATE TABLE dbo.Enrollment (CourseCode VARCHAR(10) NOT NULL, Term SMALLINT NOT NULL, StudentId INT NOT NULL, Grade CHAR(2) NULL, EnrolledOn DATETIME2 NULL,
  PRIMARY KEY (CourseCode, Term, StudentId), FOREIGN KEY (CourseCode, Term) REFERENCES dbo.Course(CourseCode, Term));
INSERT INTO dbo.Course VALUES ('BIO101',2025,N'Intro Biology'),('BIO101',2026,N'Intro Biology'),('CHEM200',2026,N'Organic Chemistry'),('ART110',2026,N'Drawing & Colour');
INSERT INTO dbo.Enrollment VALUES ('BIO101',2025,1,'A','2025-01-10'),('BIO101',2026,1,'B+','2026-01-11 09:30'),('BIO101',2026,2,NULL,NULL),('CHEM200',2026,1,'C','2026-02-01'),('ART110',2026,3,'A-','2026-03-03 14:05:06.1234567');
GO
-- binaries
CREATE TABLE dbo.Attachment (AttachmentId INT IDENTITY(1,1) PRIMARY KEY, FileName NVARCHAR(200) NOT NULL, MimeType NVARCHAR(100) NULL, Content VARBINARY(MAX) NULL, Thumbnail IMAGE NULL, Hash BINARY(16) NULL, RowVer ROWVERSION);
GO
INSERT INTO dbo.Attachment (FileName, MimeType, Content) VALUES (N'tiny.bin', N'application/octet-stream', 0x0b30557a), (N'null.bin', NULL, NULL);
GO
UPDATE dbo.Attachment SET Hash = HASHBYTES('MD5', Content) WHERE Content IS NOT NULL;
GO
-- text edge cases
CREATE TABLE dbo.Note (NoteId INT IDENTITY(1,1) PRIMARY KEY, Title NVARCHAR(200) NOT NULL, Body NVARCHAR(MAX) NULL, Tag NVARCHAR(30) NULL, Score DECIMAL(9,3) NULL, IsPinned BIT NULL, CreatedAt DATETIMEOFFSET NULL, DueDate DATE NULL, ExternalGuid UNIQUEIDENTIFIER NULL, Rating FLOAT NULL, Doc XML NULL);
INSERT INTO dbo.Note (Title, Body, Tag, Score, IsPinned, CreatedAt, DueDate, ExternalGuid, Rating, Doc) VALUES
 (N'Plain ascii', N'Hello world', N'misc', 1.5, 1, '2026-01-01T10:00:00+00:00', '2026-02-01', NEWID(), 3.14159, N'<a>1</a>'),
 (N'Emoji 🌱🌻 garden', N'Plant 🌷 tulips; family 👨‍👩‍👧‍👦 and flags 🇬🇧🇯🇵', N'emoji', -2.25, 0, '2026-03-01T23:59:59+05:30', NULL, NEWID(), NULL, NULL),
 (N'Ünïcödé — RTL עברית العربية', N'Mixed: 日本語テキスト, 한국어, Ελληνικά, zero-width[​] here, combining é', N'unicode', 0, NULL, NULL, NULL, NULL, -0.0001, NULL),
 (N'Long body', REPLICATE(CAST(N'Lorem ipsum dolor sit amet, consectetur adipiscing elit. ' AS NVARCHAR(MAX)), 400), N'long', 999999.999, 1, SYSDATETIMEOFFSET(), '9999-12-31', NEWID(), 1e300, NULL),
 (REPLICATE(N'W', 200), N'title at max length 200', NULL, NULL, NULL, NULL, '0001-01-01', NULL, NULL, NULL),
 (N'<script>alert(1)</script>', N'"quotes" ''single'' \backslash\ and newlines
line2
line3	tab', N'<b>x</b>', NULL, NULL, NULL, NULL, NULL, NULL, NULL),
 (N'   leading/trailing spaces   ', N'', N'', NULL, NULL, NULL, NULL, NULL, NULL, NULL),
 (N'NULL', N'NULL', N'null', NULL, NULL, NULL, NULL, NULL, NULL, NULL);
GO
-- fragmentation: random GUID clustered key, then delete a lot
CREATE TABLE dbo.EventLog (EventId UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID() PRIMARY KEY CLUSTERED, Source NVARCHAR(50) NOT NULL, Payload NVARCHAR(400) NULL, LoggedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(), Severity TINYINT NOT NULL);
CREATE INDEX IX_EventLog_Source ON dbo.EventLog(Source);
CREATE INDEX IX_EventLog_LoggedAt ON dbo.EventLog(LoggedAt) INCLUDE (Severity);
CREATE INDEX IX_EventLog_Dup ON dbo.EventLog(Source);  -- duplicate index
GO
SET NOCOUNT ON;
DECLARE @i INT = 0;
WHILE @i < 1
BEGIN
  INSERT INTO dbo.EventLog (Source, Payload, Severity)
  SELECT CHOOSE(r % 5 + 1, N'web', N'api', N'worker', N'db', N'cron'), REPLICATE(N'x', r % 300), r % 5
  FROM (SELECT TOP 50 ABS(CHECKSUM(NEWID())) AS r FROM sys.all_objects a CROSS JOIN sys.all_objects b) q;
  SET @i += 1;
END
DELETE FROM dbo.EventLog WHERE Severity = 2;
GO
-- unindexed FK + orphan + duplicate data for Data issues
CREATE TABLE dbo.Review (ReviewId INT NOT NULL PRIMARY KEY, ProductId INT NOT NULL, CustomerId INT NULL, Stars TINYINT NOT NULL CHECK (Stars BETWEEN 1 AND 5), Comment NVARCHAR(500) NULL);
INSERT INTO dbo.Review VALUES (1,1,1,5,N'Great compost'),(2,2,NULL,3,NULL),(3,99,2,1,N'orphan product 99'),(4,1,1,5,N'Great compost');
ALTER TABLE dbo.Review WITH NOCHECK ADD CONSTRAINT FK_Review_Product FOREIGN KEY (ProductId) REFERENCES dbo.Product(ProductId);
ALTER TABLE dbo.Review ADD CONSTRAINT FK_Review_Customer FOREIGN KEY (CustomerId) REFERENCES dbo.Customer(CustomerId);
GO
-- self-referencing hierarchy + column name casing variants
CREATE TABLE dbo.Employee (EmployeeID INT NOT NULL PRIMARY KEY, manager_id INT NULL REFERENCES dbo.Employee(EmployeeID), full_name NVARCHAR(80) NOT NULL, email_address VARCHAR(120) NULL, ssn_id CHAR(11) NULL, HireDate DATE NULL, user_uuid UNIQUEIDENTIFIER NULL, ipAddress VARCHAR(45) NULL, URL VARCHAR(200) NULL);
INSERT INTO dbo.Employee VALUES (1,NULL,N'Ada Root','ada@example.com','111-22-3333','2020-01-01',NEWID(),'10.0.0.1','https://example.com'),(2,1,N'Bo Mid',NULL,NULL,NULL,NULL,'::1',NULL),(3,2,N'Cy Leaf','cy@example.com',NULL,'2024-05-05',NULL,NULL,NULL);
GO
-- view for View diff
CREATE VIEW dbo.vOpenOrders AS SELECT o.OrderId, c.Name AS CustomerName, o.Total FROM dbo.SalesOrder o JOIN dbo.Customer c ON c.CustomerId = o.CustomerId WHERE o.Status = N'Open';
GO
CREATE VIEW sales.vOpenOrders AS SELECT o.OrderId, c.Name AS CustomerName, o.Total, o.OrderDate FROM dbo.SalesOrder o JOIN dbo.Customer c ON c.CustomerId = o.CustomerId WHERE o.Status IN (N'Open', N'Packed');
GO
-- table with no primary key, and a heap
CREATE TABLE dbo.ImportStaging (RawLine NVARCHAR(400) NULL, LoadedAt DATETIME NULL);
INSERT INTO dbo.ImportStaging VALUES (N'a,b,c', GETDATE()),(N'a,b,c', GETDATE()),(NULL,NULL);
GO
-- empty table
CREATE TABLE dbo.EmptyThing (EmptyThingId INT IDENTITY PRIMARY KEY, Label NVARCHAR(20) NOT NULL);
GO
-- huge schema: 250 tables
DECLARE @t INT = 1, @sql NVARCHAR(MAX);
WHILE @t <= 250
BEGIN
  SET @sql = N'CREATE TABLE dbo.Wide' + RIGHT('000' + CAST(@t AS NVARCHAR(4)), 3) + N' (Wide' + RIGHT('000' + CAST(@t AS NVARCHAR(4)), 3) + N'Id INT IDENTITY PRIMARY KEY, CustomerId INT NULL REFERENCES dbo.Customer(CustomerId), ColA NVARCHAR(50) NULL, ColB INT NULL, ColC DATETIME2 NULL, ColD DECIMAL(10,2) NULL); INSERT INTO dbo.Wide' + RIGHT('000' + CAST(@t AS NVARCHAR(4)), 3) + N' (CustomerId, ColA, ColB) VALUES (1, N''a'', 1);';
  EXEC sp_executesql @sql; SET @t += 1;
END
GO
-- a wide table (many columns)
DECLARE @c INT = 1, @cols NVARCHAR(MAX) = N'';
WHILE @c <= 120 BEGIN SET @cols += N', Column' + CAST(@c AS NVARCHAR(4)) + N' NVARCHAR(40) NULL'; SET @c += 1; END
EXEC (N'CREATE TABLE dbo.VeryWideRow (VeryWideRowId INT IDENTITY PRIMARY KEY' + @cols + N')');
EXEC (N'INSERT INTO dbo.VeryWideRow (Column1, Column60, Column120) VALUES (N''first'', N''middle'', N''last'')');
GO
CREATE TABLE dbo.conversations (id INT IDENTITY PRIMARY KEY, title NVARCHAR(200) NULL);
CREATE TABLE dbo.messages (id INT IDENTITY PRIMARY KEY, conversation_id INT NOT NULL REFERENCES dbo.conversations(id), role NVARCHAR(20) NOT NULL, content NVARCHAR(MAX) NULL, created_at DATETIME2 NULL);
GO
