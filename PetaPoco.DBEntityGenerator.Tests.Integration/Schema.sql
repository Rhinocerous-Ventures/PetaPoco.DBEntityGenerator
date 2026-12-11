IF OBJECT_ID('dbo.WidgetNames', 'V') IS NOT NULL DROP VIEW dbo.WidgetNames;
GO
IF OBJECT_ID('dbo.Widgets', 'U') IS NOT NULL DROP TABLE dbo.Widgets;
GO
CREATE TABLE dbo.Widgets
(
    Id          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Widgets PRIMARY KEY,
    Name        nvarchar(50) NOT NULL,
    Code        varchar(10) NULL,
    Notes       nvarchar(max) NULL,
    Qty         int NULL CONSTRAINT CK_Widgets_Qty CHECK (Qty > 0 AND Qty <= 100),
    Status      varchar(1) NULL CONSTRAINT CK_Widgets_Status CHECK (Status IN ('A', 'I', 'C')),
    StartDate   datetime2 NOT NULL,
    EndDate     datetime2 NULL,
    Price       decimal(9,2) NULL CONSTRAINT CK_Widgets_Price CHECK (Price >= 0),
    Active      bit NOT NULL CONSTRAINT DF_Widgets_Active DEFAULT (1) CONSTRAINT CK_Widgets_Active CHECK (Active IN (0, 1)),
    Label       nvarchar(20) COLLATE Latin1_General_CS_AS NULL CONSTRAINT CK_Widgets_Label CHECK (Label <> 'x'),
    Region      nvarchar(5) COLLATE Latin1_General_CI_AI NULL CONSTRAINT CK_Widgets_Region CHECK (Region = 'N'),
    Temperature int NULL CONSTRAINT CK_Widgets_Temperature CHECK (Temperature >= -40),
    Reversed    int NULL CONSTRAINT CK_Widgets_Reversed CHECK (0 < Reversed),
    LegacyDate  datetime NULL,
    SmallDate   smalldatetime NULL,
    Created     datetime2 NOT NULL CONSTRAINT DF_Widgets_Created DEFAULT (sysutcdatetime()),
    Total       AS (ISNULL(Qty, 0) * 2),
    Payload     varbinary(max) NULL,
    Thumb       binary(16) NULL,
    RowVer      rowversion,
    CONSTRAINT CK_Widgets_Dates CHECK (EndDate >= StartDate),
    CONSTRAINT CK_Widgets_NameNotBlank CHECK (LEN(LTRIM(RTRIM(Name))) > 0),
    CONSTRAINT CK_Widgets_Legacy CHECK (Name NOT LIKE 'zz%'),
    CONSTRAINT CK_Widgets_Disabled CHECK (Qty <> 13)
);
GO
ALTER TABLE dbo.Widgets NOCHECK CONSTRAINT CK_Widgets_Disabled;
GO
CREATE VIEW dbo.WidgetNames AS SELECT Id, Name FROM dbo.Widgets;
GO
