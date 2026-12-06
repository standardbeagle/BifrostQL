-- Hartwell Industrial Supply: the order-entry database behind a desktop
-- line-of-business app written around 2010. Fictional company; the schema
-- keeps the habits of its era on purpose: tbl prefixes, abbreviated column
-- names, money columns, one-letter status codes, a composite key on stock.
-- BifrostQL reads it as-is: nothing here was written for BifrostQL.

CREATE TABLE dbo.tblWarehouse (
    WhseCode   char(3)      NOT NULL CONSTRAINT PK_tblWarehouse PRIMARY KEY,
    WhseName   nvarchar(30) NOT NULL,
    City       nvarchar(30) NOT NULL,
    State      char(2)      NOT NULL
);

CREATE TABLE dbo.tblItem (
    ItemNo       varchar(12)  NOT NULL CONSTRAINT PK_tblItem PRIMARY KEY,
    ItemDesc     nvarchar(60) NOT NULL,
    UOM          char(2)      NOT NULL,
    UnitPrice    money        NOT NULL,
    VendorCode   varchar(8)   NULL,
    Discontinued bit          NOT NULL CONSTRAINT DF_tblItem_Disc DEFAULT 0
);

-- One row per item per warehouse: the composite key the old app's
-- inventory screen edits.
CREATE TABLE dbo.tblStock (
    WhseCode    char(3)     NOT NULL CONSTRAINT FK_tblStock_Whse REFERENCES dbo.tblWarehouse (WhseCode),
    ItemNo      varchar(12) NOT NULL CONSTRAINT FK_tblStock_Item REFERENCES dbo.tblItem (ItemNo),
    BinLoc      varchar(8)  NULL,
    QtyOnHand   int         NOT NULL,
    ReorderPt   smallint    NOT NULL,
    LastCountDt datetime    NULL,
    DeletedDt   datetime    NULL,
    CONSTRAINT PK_tblStock PRIMARY KEY (WhseCode, ItemNo)
);

CREATE TABLE dbo.tblCustomer (
    CustID      int          IDENTITY(1001,1) NOT NULL CONSTRAINT PK_tblCustomer PRIMARY KEY,
    CustName    nvarchar(40) NOT NULL,
    Contact     nvarchar(40) NULL,
    Phone       varchar(20)  NULL,
    City        nvarchar(30) NULL,
    State       char(2)      NULL,
    CreditLimit money        NOT NULL CONSTRAINT DF_tblCustomer_Credit DEFAULT 5000,
    TermsCode   char(4)      NOT NULL CONSTRAINT DF_tblCustomer_Terms DEFAULT 'N30',
    DateAdded   datetime     NOT NULL CONSTRAINT DF_tblCustomer_Added DEFAULT GETDATE()
);

CREATE TABLE dbo.tblOrderHdr (
    OrdNo    int         IDENTITY(500001,1) NOT NULL CONSTRAINT PK_tblOrderHdr PRIMARY KEY,
    CustID   int         NOT NULL CONSTRAINT FK_tblOrderHdr_Cust REFERENCES dbo.tblCustomer (CustID),
    OrdDate  datetime    NOT NULL,
    ShipWhse char(3)     NOT NULL CONSTRAINT FK_tblOrderHdr_Whse REFERENCES dbo.tblWarehouse (WhseCode),
    ShipVia  varchar(10) NULL,
    PONum    varchar(20) NULL,
    Status   char(1)     NOT NULL  -- O open, S shipped, B backorder, X void
);

CREATE TABLE dbo.tblOrderLine (
    LineID    int         IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblOrderLine PRIMARY KEY,
    OrdNo     int         NOT NULL CONSTRAINT FK_tblOrderLine_Ord REFERENCES dbo.tblOrderHdr (OrdNo),
    ItemNo    varchar(12) NOT NULL CONSTRAINT FK_tblOrderLine_Item REFERENCES dbo.tblItem (ItemNo),
    Qty       int         NOT NULL,
    UnitPrice money       NOT NULL
);
