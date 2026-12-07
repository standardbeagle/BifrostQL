-- Gridwise: a metering service's SQL Server database, shared by the
-- utilities it serves (UtilityId). Smart meters report a reading every 15
-- minutes, and each utility's nightly job loads them into dbo.Reading.
CREATE TABLE dbo.Meter (
  MeterId INT NOT NULL PRIMARY KEY,
  Address NVARCHAR(100) NOT NULL
);

CREATE TABLE dbo.Reading (
  ReadingId BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
  UtilityId INT NOT NULL,
  MeterId INT NOT NULL REFERENCES dbo.Meter(MeterId),
  ReadAt DATETIME2(0) NOT NULL,
  Kwh DECIMAL(10,3) NOT NULL,
  LoadedOn DATETIME2(3) NULL
);
CREATE INDEX IX_Reading_Meter ON dbo.Reading (MeterId, ReadAt);
GO

-- 200 meters, and last week's readings for each (set-based, so the seed is
-- quick): 96 readings a day for 7 days.
INSERT INTO dbo.Meter (MeterId, Address)
SELECT n, CONCAT(100 + n * 4, ' ', CHOOSE(n % 6 + 1, 'Elm St', 'Cedar Ave', 'Harbor Rd', 'Oak Ln', 'Mill St', 'Ridge Dr'))
FROM (SELECT TOP 200 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) m;
GO

INSERT INTO dbo.Reading (UtilityId, MeterId, ReadAt, Kwh, LoadedOn)
SELECT m.MeterId % 2 + 1, m.MeterId, DATEADD(MINUTE, 15 * q.n, '2026-11-28T00:00:00'),
  CAST(0.1 + ((m.MeterId * 37 + q.n * 11) % 900) / 1000.0 AS DECIMAL(10,3)),
  DATEADD(DAY, q.n / 96 + 1, '2026-11-28T02:00:00')
FROM dbo.Meter m
CROSS JOIN (SELECT TOP 672 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) q;
GO
