-- Fieldstone: one SQL Server database behind a field-service SaaS. Every
-- customer company is a tenant; each tenant-owned table carries TenantId.
CREATE TABLE dbo.Tenant (
  TenantId INT NOT NULL PRIMARY KEY,
  Name NVARCHAR(80) NOT NULL
);

CREATE TABLE dbo.Crew (
  CrewId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
  TenantId INT NOT NULL REFERENCES dbo.Tenant(TenantId),
  Name NVARCHAR(60) NOT NULL
);

CREATE TABLE dbo.Job (
  JobId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
  TenantId INT NOT NULL REFERENCES dbo.Tenant(TenantId),
  CrewId INT NOT NULL REFERENCES dbo.Crew(CrewId),
  Customer NVARCHAR(80) NOT NULL,
  ScheduledOn DATE NOT NULL,
  Status NVARCHAR(20) NOT NULL,
  Total DECIMAL(10,2) NOT NULL
);
CREATE INDEX IX_Job_Tenant ON dbo.Job (TenantId, ScheduledOn);
