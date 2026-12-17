-- =====================================================================================================
-- AI documents: every table that "Extract with AI" (DocAi) and the bill workflow (phases 1, 2 and 3)
-- need in a company database, in one script.
--
-- Company database only (ForwardingUniFreight, ForwardingCPWorld, ...). Run it in SSMS (no SQLCMD mode)
-- with the company database selected. Stop the site while it runs.
--
-- The objects are the kit's own: ForwardingUniFreight Forwarding.MvcApp\Models\Operations\Operations\
-- BillWorkflow\Sql\InstallBillWorkflow.sql. Every table, column, constraint, index and type below has the
-- same name and definition as there, so either script gives the same database. Change both together.
--
-- Creates:
--   AIDocumentExtractions  one row per uploaded document: the DocAi submission, its result, and the
--                          review context of its bills.
--   AIDocumentBills        one row per bill found in a document: the extracted bill, its review state and
--                          the operation created from it.
--   AIDocumentBillRows     the table type the extraction uses to save all of a document's bills at once.
--   CustomerAliases        customer names learnt from confirmed reviews.
--   PortAliases            port names learnt from confirmed reviews.
--   ContainerTypeAliases  container-type names learnt from confirmed reviews.
--   DocAiIdentity          the company code this database sends to the DocAi service.
--   IX_Operations_BillWorkflow_HouseNumber   on dbo.Operations, for the duplicate house check.
--
-- Unlike the kit's script, this one is safe to run again: it creates only what is missing and never
-- changes or deletes existing rows. It refuses to change an existing company code. Everything runs in one
-- transaction: on any error, nothing is changed.
--
-- It refuses a database that still has the old singular dbo.AIDocumentExtraction table or the old bill
-- review shape, like the kit's script: it does not rename or migrate them. It does not touch the old
-- development tables (AiDocuments, AiBills, AiBillRows, DocumentReviews, BillReviews).
--
-- Requires SQL Server 2016 or later (ISJSON checks) and the existing dbo.Defaults, dbo.Customers,
-- dbo.Ports, dbo.ContainerTypes, dbo.Users and dbo.Operations.
-- =====================================================================================================

-- Set these before running.
DECLARE @ProductCode varchar(100) = 'FWD';   -- this solution: Forwarding = FWD
DECLARE @TenantCode  varchar(100) = 'UNF';   -- UNIFREIGHT: UNF, CPWorld: CPW
DECLARE @KitDbUser   sysname      = NULL;    -- optional: the site's IIS app pool database user, for GRANT SELECT

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;


-- -----------------------------------------------------------------------------------------------------
-- 1. Checks before anything changes
-- -----------------------------------------------------------------------------------------------------

IF ISNULL(CONVERT(int, SERVERPROPERTY('ProductMajorVersion')), 0) < 13
    THROW 50000, 'SQL Server 2016 (13.x) or later is required: the JSON checks use ISJSON. Nothing was changed.', 1;

IF @@TRANCOUNT <> 0
    THROW 50000, 'Run this script outside an open transaction; it uses its own. Nothing was changed.', 1;

-- Codes are declared wider than 20 so that a long value is rejected here, not silently cut.
IF @ProductCode IS NULL OR DATALENGTH(@ProductCode) NOT BETWEEN 1 AND 20
   OR @ProductCode COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Z0-9]%'
    THROW 50001, 'ProductCode must contain 1-20 uppercase letters A-Z or digits 0-9, with no spaces or hyphens.', 1;

IF @TenantCode IS NULL OR DATALENGTH(@TenantCode) NOT BETWEEN 1 AND 20
   OR @TenantCode COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Z0-9]%'
    THROW 50001, 'TenantCode must contain 1-20 uppercase letters A-Z or digits 0-9, with no spaces or hyphens.', 1;

IF DATALENGTH(@ProductCode) + 1 + DATALENGTH(@TenantCode) > 30
    THROW 50001, 'ProductCode and TenantCode joined by a hyphen must not exceed 30 characters.', 1;

IF OBJECT_ID(N'dbo.Defaults', N'U') IS NULL OR OBJECT_ID(N'dbo.Customers', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Ports', N'U') IS NULL OR OBJECT_ID(N'dbo.Users', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ContainerTypes', N'U') IS NULL OR OBJECT_ID(N'dbo.Operations', N'U') IS NULL
    THROW 50001, 'dbo.Defaults, dbo.Customers, dbo.Ports, dbo.ContainerTypes, dbo.Users or dbo.Operations is missing. Select the correct company database before running this script.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Customers') AND name = N'ID' AND system_type_id = TYPE_ID(N'int'))
   OR NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Ports') AND name = N'ID' AND system_type_id = TYPE_ID(N'int'))
   OR NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ContainerTypes') AND name = N'ID' AND system_type_id = TYPE_ID(N'int'))
   OR NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Operations') AND name = N'ID' AND system_type_id = TYPE_ID(N'bigint'))
   OR COL_LENGTH('dbo.Operations', 'HouseNumber') IS NULL OR COL_LENGTH('dbo.Operations', 'MasterOperationID') IS NULL
   OR COL_LENGTH('dbo.Operations', 'BLType') IS NULL
    THROW 50001, 'Expected Customers.ID, Ports.ID and ContainerTypes.ID as int, Operations.ID as bigint, and Operations.HouseNumber, MasterOperationID and BLType. Check the company database schema.', 1;

-- The old singular table is refused, never renamed or left behind (the kit's script does the same).
IF OBJECT_ID(N'dbo.AIDocumentExtraction') IS NOT NULL
    THROW 50003, 'dbo.AIDocumentExtraction (the old singular table) exists. This script does not rename or migrate it: back it up, then drop dbo.AIDocumentBills, dbo.AIDocumentExtraction and type dbo.AIDocumentBillRows, and run this script again.', 1;

IF OBJECT_ID(N'dbo.AIDocumentBills', N'U') IS NOT NULL
   AND (COL_LENGTH('dbo.AIDocumentBills', 'AIDocumentExtractionID') IS NULL
        OR COL_LENGTH('dbo.AIDocumentBills', 'ReferencesConfirmedBy') IS NULL
        OR COL_LENGTH('dbo.AIDocumentBills', 'OperationID') IS NULL)
    THROW 50003, 'dbo.AIDocumentBills has the old review shape (no ReferencesConfirmedBy or OperationID). This script does not migrate it: back it up and drop it, then run this script again.', 1;

IF OBJECT_ID(N'dbo.AIDocumentBills', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.AIDocumentExtractions', N'U') IS NULL
    THROW 50003, 'dbo.AIDocumentBills exists without dbo.AIDocumentExtractions. Check the company database schema.', 1;

IF TYPE_ID(N'dbo.AIDocumentBillRows') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.table_types tt INNER JOIN sys.key_constraints k ON k.parent_object_id = tt.type_table_object_id
                   WHERE tt.user_type_id = TYPE_ID(N'dbo.AIDocumentBillRows') AND k.type = 'PK')
    THROW 50003, 'Type dbo.AIDocumentBillRows has the old shape (no primary key). Drop it, then run this script again.', 1;

IF (OBJECT_ID(N'dbo.CustomerAliases', N'U') IS NOT NULL AND COL_LENGTH('dbo.CustomerAliases', 'SourceAIDocumentBillID') IS NULL)
   OR (OBJECT_ID(N'dbo.PortAliases', N'U') IS NOT NULL AND COL_LENGTH('dbo.PortAliases', 'SourceAIDocumentBillID') IS NULL)
   OR (OBJECT_ID(N'dbo.ContainerTypeAliases', N'U') IS NOT NULL AND COL_LENGTH('dbo.ContainerTypeAliases', 'SourceAIDocumentBillID') IS NULL)
    THROW 50003, 'dbo.CustomerAliases, dbo.PortAliases or dbo.ContainerTypeAliases exists without SourceAIDocumentBillID. Check the table before running this script again.', 1;

IF OBJECT_ID(N'dbo.DocAiIdentity') IS NOT NULL AND OBJECT_ID(N'dbo.DocAiIdentity', N'U') IS NULL
    THROW 50001, 'dbo.DocAiIdentity exists but is not a table. Check the company database schema.', 1;

-- Shows which company database this is, so the codes above can be checked against it.
SELECT DB_NAME() AS CompanyDatabase;
SELECT TOP (1) ID, CompanyName, UnEditableCompanyName FROM dbo.Defaults ORDER BY ID;

BEGIN TRY
    BEGIN TRANSACTION;

    -- -------------------------------------------------------------------------------------------------
    -- 2. DocAiIdentity: one row per solution (product). The site reads its own product's row and
    --    compares the whole catalog consumerCode with ConsumerCode. An existing code is never changed.
    --    UNIFREIGHT and CPWorld share UnEditableCompanyName, so that column cannot identify the company.
    -- -------------------------------------------------------------------------------------------------
    IF OBJECT_ID(N'dbo.DocAiIdentity', N'U') IS NULL
        CREATE TABLE dbo.DocAiIdentity
        (
            ProductCode varchar(20) NOT NULL,
            TenantCode varchar(20) NOT NULL,
            ConsumerCode AS (ProductCode + '-' + TenantCode) PERSISTED,
            CONSTRAINT PK_DocAiIdentity PRIMARY KEY (ProductCode),
            CONSTRAINT CK_DocAiIdentity_ProductCode CHECK (LEN(ProductCode) > 0),
            CONSTRAINT CK_DocAiIdentity_TenantCode CHECK (LEN(TenantCode) > 0)
        );

    IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.DocAiIdentity') AND name = N'Id')
        THROW 50001, 'dbo.DocAiIdentity has the old (Id, TenantCode) shape. It was never released: drop dbo.DocAiIdentity and run this script again.', 1;

    IF (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.DocAiIdentity')) <> 3
       OR NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.DocAiIdentity')
           AND name = N'ProductCode' AND user_type_id = TYPE_ID(N'varchar') AND max_length = 20
           AND is_nullable = 0 AND is_identity = 0 AND is_computed = 0)
       OR NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.DocAiIdentity')
           AND name = N'TenantCode' AND user_type_id = TYPE_ID(N'varchar') AND max_length = 20
           AND is_nullable = 0 AND is_identity = 0 AND is_computed = 0)
       OR NOT EXISTS (SELECT 1 FROM sys.computed_columns WHERE object_id = OBJECT_ID(N'dbo.DocAiIdentity')
           AND name = N'ConsumerCode' AND is_persisted = 1)
       OR NOT EXISTS (SELECT 1 FROM sys.indexes i
           INNER JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
           INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
           WHERE i.object_id = OBJECT_ID(N'dbo.DocAiIdentity') AND i.is_primary_key = 1
               AND c.name = N'ProductCode' AND ic.key_ordinal = 1
               AND NOT EXISTS (SELECT 1 FROM sys.index_columns other
                   WHERE other.object_id = i.object_id AND other.index_id = i.index_id AND other.key_ordinal > 1))
        THROW 50001, 'dbo.DocAiIdentity has an incompatible shape; expected ProductCode varchar(20) NOT NULL primary key, TenantCode varchar(20) NOT NULL and persisted computed ConsumerCode.', 1;

    -- Dynamic SQL: compiled only after the shape check, including when an existing table has missing columns.
    EXEC sys.sp_executesql N'
        DECLARE @ExistingCode varchar(20), @Message nvarchar(2048);
        SELECT @ExistingCode = TenantCode FROM dbo.DocAiIdentity WITH (UPDLOCK, HOLDLOCK) WHERE ProductCode = @ProductCode;
        IF @ExistingCode IS NOT NULL
        BEGIN
            IF @ExistingCode COLLATE Latin1_General_100_BIN2 = @TenantCode COLLATE Latin1_General_100_BIN2
               AND DATALENGTH(@ExistingCode) = DATALENGTH(@TenantCode)
                PRINT ''DocAiIdentity already set: '' + @ProductCode + ''-'' + @TenantCode + ''.'';
            ELSE
            BEGIN
                SET @Message = @ProductCode + N'' already belongs to '' + @ProductCode + N''-'' + @ExistingCode
                    + N''; refusing to overwrite with '' + @ProductCode + N''-'' + @TenantCode
                    + N''. Changing a company code is a separate, deliberate step.'';
                THROW 50002, @Message, 1;
            END;
        END
        ELSE
        BEGIN
            INSERT dbo.DocAiIdentity (ProductCode, TenantCode) VALUES (@ProductCode, @TenantCode);
            PRINT ''DocAiIdentity set: '' + @ProductCode + ''-'' + @TenantCode + ''.'';
        END;', N'@ProductCode varchar(20), @TenantCode varchar(20)', @ProductCode = @ProductCode, @TenantCode = @TenantCode;

    -- -------------------------------------------------------------------------------------------------
    -- 3. AIDocumentExtractions: one row per document submission, from upload to the stored result
    --    (phase 1), plus the review context of its bills. ID is sent to DocAi as clientRequestId. A retry
    --    by the user is a NEW row; a duplicate binding of the same run on the same business record points
    --    to its owner through SupersededByExtractionID.
    -- -------------------------------------------------------------------------------------------------
    IF OBJECT_ID(N'dbo.AIDocumentExtractions', N'U') IS NULL
        CREATE TABLE dbo.AIDocumentExtractions
        (
            ID uniqueidentifier NOT NULL,
            RemoteJobId uniqueidentifier NULL,
            RemoteRunNo smallint NULL,
            RunReason varchar(20) NULL,
            ChangesJson nvarchar(max) NULL,
            SupersededByExtractionID uniqueidentifier NULL,
            ExtractionStatus varchar(12) NOT NULL CONSTRAINT DF_AIDocumentExtractions_ExtractionStatus DEFAULT ('Pending'),
            RequestedDocumentTypeCode varchar(20) NOT NULL,
            ResolvedDocumentTypeCode varchar(20) NULL,
            ResultType varchar(32) NULL,
            RequestedShippingLineCode varchar(20) NULL,
            Reprocess bit NOT NULL CONSTRAINT DF_AIDocumentExtractions_Reprocess DEFAULT (0),
            EntityName varchar(50) NULL,
            EntityID bigint NULL,
            StoredFileName varchar(64) NOT NULL,
            OriginalFileName nvarchar(260) NOT NULL,
            FileSha256 binary(32) NOT NULL,
            PageCount smallint NULL,
            BillsStatus varchar(12) NULL,
            BillsExpectedCount int NULL,
            ResultJson nvarchar(max) NULL,
            ErrorCode varchar(50) NULL,
            ErrorMessage nvarchar(500) NULL,
            SubmitAttempts tinyint NOT NULL CONSTRAINT DF_AIDocumentExtractions_SubmitAttempts DEFAULT (0),
            NextSubmitAt datetime NULL,
            CreatedByUserID int NULL,
            CreatedAt datetime NOT NULL CONSTRAINT DF_AIDocumentExtractions_CreatedAt DEFAULT (GETDATE()),
            SubmittedAt datetime NULL,
            CompletedAt datetime NULL, -- phase 1 completion; independent from bill completion
            LastCheckedAt datetime NULL,
            ClaimToken uniqueidentifier NULL,
            StoredFileDeletedAt datetime NULL,
            ResultPurgedAt datetime NULL,
            RowVersion rowversion NOT NULL,
            ReviewOwnerUserID int NULL,
            ReviewContextJson nvarchar(max) NULL,
            CONSTRAINT PK_AIDocumentExtractions PRIMARY KEY (ID),
            CONSTRAINT CK_AIDocumentExtractions_ExtractionStatus CHECK (ExtractionStatus IN ('Pending', 'Submitted', 'Completed', 'Failed', 'Cancelled')),
            CONSTRAINT CK_AIDocumentExtractions_BillsStatus CHECK (BillsStatus IN ('Ready', 'Failed')),
            CONSTRAINT CK_AIDocumentExtractions_ReviewOwnerUserID CHECK (ReviewOwnerUserID > 0)
        );

    -- Dynamic SQL so that an older server stops at the version check above, not at compile time.
    IF OBJECT_ID(N'dbo.CK_AIDocumentExtractions_ReviewContextJson', N'C') IS NULL
        EXEC (N'ALTER TABLE dbo.AIDocumentExtractions ADD CONSTRAINT CK_AIDocumentExtractions_ReviewContextJson CHECK (ISJSON(ReviewContextJson) = 1);');

    -- Demo mode was removed before release; databases made by earlier versions of this script still have
    -- IsDemo. Its four indexes are dropped here and recreated below without it. Dynamic SQL: the column may
    -- not exist when the script is compiled.
    IF COL_LENGTH('dbo.AIDocumentExtractions', 'IsDemo') IS NOT NULL
    BEGIN
        DECLARE @DemoRows int, @DemoDefault sysname, @DropDemoDefault nvarchar(400);
        EXEC sys.sp_executesql N'SELECT @Count = COUNT(*) FROM dbo.AIDocumentExtractions WHERE IsDemo = 1;',
            N'@Count int OUTPUT', @Count = @DemoRows OUTPUT;
        IF @DemoRows > 0
            THROW 50003, 'dbo.AIDocumentExtractions has Demo-mode rows (IsDemo = 1). Demo mode was removed and those rows are test data: delete them and their dbo.AIDocumentBills rows, then run this script again.', 1;

        IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_RemoteRun', 'IndexID') IS NOT NULL
            DROP INDEX IX_AIDocumentExtractions_RemoteRun ON dbo.AIDocumentExtractions;
        IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_File', 'IndexID') IS NOT NULL
            DROP INDEX IX_AIDocumentExtractions_File ON dbo.AIDocumentExtractions;
        IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_Due', 'IndexID') IS NOT NULL
            DROP INDEX IX_AIDocumentExtractions_Due ON dbo.AIDocumentExtractions;
        IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_Recent', 'IndexID') IS NOT NULL
            DROP INDEX IX_AIDocumentExtractions_Recent ON dbo.AIDocumentExtractions;

        SELECT @DemoDefault = dc.name
        FROM sys.default_constraints dc
        INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID(N'dbo.AIDocumentExtractions') AND c.name = N'IsDemo';
        IF @DemoDefault IS NOT NULL
        BEGIN
            SET @DropDemoDefault = N'ALTER TABLE dbo.AIDocumentExtractions DROP CONSTRAINT ' + QUOTENAME(@DemoDefault) + N';';
            EXEC sys.sp_executesql @DropDemoDefault;
        END;
        EXEC (N'ALTER TABLE dbo.AIDocumentExtractions DROP COLUMN IsDemo;');
        PRINT 'Removed the IsDemo column from dbo.AIDocumentExtractions.';
    END;

    -- A filtered index's WHERE is compiled with the whole script, before the checks above run; dynamic SQL
    -- keeps an existing table with missing columns at the friendly refusal instead of "Invalid column name".
    -- Non-unique: separate entities can legitimately share a remote job/run.
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_RemoteRun', 'IndexID') IS NULL
        EXEC (N'CREATE INDEX IX_AIDocumentExtractions_RemoteRun
            ON dbo.AIDocumentExtractions(RemoteJobId, RemoteRunNo)
            INCLUDE (EntityName, EntityID, SupersededByExtractionID, ExtractionStatus, CreatedAt)
            WHERE RemoteJobId IS NOT NULL AND RemoteRunNo IS NOT NULL;');
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_File', 'IndexID') IS NULL
        CREATE INDEX IX_AIDocumentExtractions_File
            ON dbo.AIDocumentExtractions(FileSha256, RequestedDocumentTypeCode, EntityID, CreatedAt DESC)
            INCLUDE (RequestedShippingLineCode, EntityName, ExtractionStatus, RemoteJobId, RemoteRunNo, SupersededByExtractionID, ResultPurgedAt);
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_Due', 'IndexID') IS NULL
        CREATE INDEX IX_AIDocumentExtractions_Due
            ON dbo.AIDocumentExtractions(ExtractionStatus, NextSubmitAt)
            INCLUDE (LastCheckedAt, SubmittedAt);
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_Recent', 'IndexID') IS NULL
        CREATE INDEX IX_AIDocumentExtractions_Recent
            ON dbo.AIDocumentExtractions(CreatedAt DESC, ID DESC);
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentExtractions'), N'IX_AIDocumentExtractions_Superseded', 'IndexID') IS NULL
        EXEC (N'CREATE INDEX IX_AIDocumentExtractions_Superseded
            ON dbo.AIDocumentExtractions(SupersededByExtractionID) INCLUDE (ExtractionStatus)
            WHERE SupersededByExtractionID IS NOT NULL;');

    -- -------------------------------------------------------------------------------------------------
    -- 4. AIDocumentBills: one row per bill found in a document, with its phase 2/3 workflow fields.
    --    ReviewStatus: 0 NotStarted, 1 InReview, 2 ReferencesConfirmed, 3 Completed.
    --    OperationID is the child operation created from the bill (API name: CreatedOperationID).
    --    Bill rows are never deleted or re-inserted, so their IDs stay stable for the review and aliases.
    -- -------------------------------------------------------------------------------------------------
    IF OBJECT_ID(N'dbo.AIDocumentBills', N'U') IS NULL
        CREATE TABLE dbo.AIDocumentBills
        (
            ID uniqueidentifier NOT NULL CONSTRAINT DF_AIDocumentBills_ID DEFAULT (NEWID()),
            AIDocumentExtractionID uniqueidentifier NOT NULL,
            BillIndex int NOT NULL,
            BillJson nvarchar(max) NOT NULL,
            BillWithConfidenceJson nvarchar(max) NOT NULL,
            Version int NOT NULL CONSTRAINT DF_AIDocumentBills_Version DEFAULT (1),
            ReviewStatus int NOT NULL CONSTRAINT DF_AIDocumentBills_ReviewStatus DEFAULT (0),
            ReferenceResolutionsJson nvarchar(max) NULL,
            IssuesJson nvarchar(max) NULL,
            ReferencesConfirmedBy int NULL,
            ReferencesConfirmedAt datetime2(7) NULL,
            UpdatedBy int NULL,
            UpdatedAt datetime2(7) NULL,
            CompletedBy int NULL,
            CompletedAt datetime2(7) NULL,
            OperationID bigint NULL,
            CONSTRAINT PK_AIDocumentBills PRIMARY KEY (ID),
            CONSTRAINT UQ_AIDocumentBills_Extraction_BillIndex UNIQUE (AIDocumentExtractionID, BillIndex),
            CONSTRAINT FK_AIDocumentBills_AIDocumentExtractions FOREIGN KEY (AIDocumentExtractionID) REFERENCES dbo.AIDocumentExtractions(ID),
            CONSTRAINT FK_AIDocumentBills_Operations FOREIGN KEY (OperationID) REFERENCES dbo.Operations(ID),
            CONSTRAINT CK_AIDocumentBills_BillIndex CHECK (BillIndex >= 0),
            CONSTRAINT CK_AIDocumentBills_Version CHECK (Version >= 1),
            CONSTRAINT CK_AIDocumentBills_ReviewStatus CHECK (ReviewStatus IN (0,1,2,3)),
            CONSTRAINT CK_AIDocumentBills_ReviewData CHECK (
                (ReviewStatus = 0 AND ReferenceResolutionsJson IS NULL AND IssuesJson IS NULL AND UpdatedBy IS NULL AND UpdatedAt IS NULL)
                OR (ReviewStatus <> 0 AND ReferenceResolutionsJson IS NOT NULL AND IssuesJson IS NOT NULL
                    AND UpdatedBy IS NOT NULL AND UpdatedBy > 0 AND UpdatedAt IS NOT NULL)),
            CONSTRAINT CK_AIDocumentBills_ReferencesConfirmed CHECK (
                (ReviewStatus IN (2,3) AND ReferencesConfirmedBy IS NOT NULL AND ReferencesConfirmedBy > 0 AND ReferencesConfirmedAt IS NOT NULL)
                OR (ReviewStatus IN (0,1) AND ReferencesConfirmedBy IS NULL AND ReferencesConfirmedAt IS NULL)),
            CONSTRAINT CK_AIDocumentBills_Completion CHECK (
                (ReviewStatus = 3 AND OperationID IS NOT NULL AND OperationID > 0
                 AND CompletedBy IS NOT NULL AND CompletedBy > 0 AND CompletedAt IS NOT NULL)
                OR (ReviewStatus <> 3 AND OperationID IS NULL AND CompletedBy IS NULL AND CompletedAt IS NULL))
        );

    IF OBJECT_ID(N'dbo.CK_AIDocumentBills_Json', N'C') IS NULL
        EXEC (N'ALTER TABLE dbo.AIDocumentBills ADD CONSTRAINT CK_AIDocumentBills_Json CHECK (
            ISJSON(BillJson) = 1 AND ISJSON(BillWithConfidenceJson) = 1
            AND (ReferenceResolutionsJson IS NULL OR ISJSON(ReferenceResolutionsJson) = 1)
            AND (IssuesJson IS NULL OR ISJSON(IssuesJson) = 1));');

    IF INDEXPROPERTY(OBJECT_ID(N'dbo.AIDocumentBills'), N'UX_AIDocumentBills_OperationID', 'IndexID') IS NULL
        EXEC (N'CREATE UNIQUE INDEX UX_AIDocumentBills_OperationID ON dbo.AIDocumentBills(OperationID) WHERE OperationID IS NOT NULL;');

    -- AiDocumentsStore sends extracted bills through this table-valued parameter.
    IF TYPE_ID(N'dbo.AIDocumentBillRows') IS NULL
        CREATE TYPE dbo.AIDocumentBillRows AS TABLE
        (
            BillIndex int NOT NULL PRIMARY KEY,
            BillJson nvarchar(max) NOT NULL,
            BillWithConfidenceJson nvarchar(max) NOT NULL
        );

    -- -------------------------------------------------------------------------------------------------
    -- 5. CustomerAliases: customer names learnt when a reviewer confirms a bill's customer.
    --    The source bill ID is informational, so aliases survive result retention.
    -- -------------------------------------------------------------------------------------------------
    IF OBJECT_ID(N'dbo.CustomerAliases', N'U') IS NULL
        CREATE TABLE dbo.CustomerAliases
        (
            ID bigint IDENTITY(1,1) NOT NULL,
            CustomerID int NOT NULL,
            Alias nvarchar(500) NOT NULL,
            NormalizedAlias nvarchar(500) NOT NULL,
            AliasHash binary(32) NOT NULL,
            IsActive bit NOT NULL CONSTRAINT DF_CustomerAliases_IsActive DEFAULT (1),
            CreatedBy int NOT NULL,
            CreatedAt datetime2(7) NOT NULL CONSTRAINT DF_CustomerAliases_CreatedAt DEFAULT (SYSDATETIME()),
            SourceAIDocumentBillID uniqueidentifier NULL,
            CONSTRAINT PK_CustomerAliases PRIMARY KEY (ID),
            CONSTRAINT FK_CustomerAliases_Customers FOREIGN KEY (CustomerID) REFERENCES dbo.Customers(ID),
            CONSTRAINT CK_CustomerAliases_Name CHECK (LEN(NormalizedAlias) > 0),
            CONSTRAINT CK_CustomerAliases_Hash CHECK (AliasHash = CONVERT(binary(32), HASHBYTES('SHA2_256', NormalizedAlias)))
        );
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.CustomerAliases'), N'UX_CustomerAliases_Customer_Hash', 'IndexID') IS NULL
        CREATE UNIQUE INDEX UX_CustomerAliases_Customer_Hash ON dbo.CustomerAliases(CustomerID, AliasHash);
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.CustomerAliases'), N'IX_CustomerAliases_Hash_Active', 'IndexID') IS NULL
        CREATE INDEX IX_CustomerAliases_Hash_Active ON dbo.CustomerAliases(AliasHash, IsActive) INCLUDE (CustomerID, NormalizedAlias, Alias);

    -- -------------------------------------------------------------------------------------------------
    -- 6. PortAliases: port names learnt the same way, with the same storage and audit conventions.
    -- -------------------------------------------------------------------------------------------------
    IF OBJECT_ID(N'dbo.PortAliases', N'U') IS NULL
        CREATE TABLE dbo.PortAliases
        (
            ID bigint IDENTITY(1,1) NOT NULL,
            PortID int NOT NULL,
            Alias nvarchar(500) NOT NULL,
            NormalizedAlias nvarchar(500) NOT NULL,
            AliasHash binary(32) NOT NULL,
            IsActive bit NOT NULL CONSTRAINT DF_PortAliases_IsActive DEFAULT (1),
            CreatedBy int NOT NULL,
            CreatedAt datetime2(7) NOT NULL CONSTRAINT DF_PortAliases_CreatedAt DEFAULT (SYSDATETIME()),
            SourceAIDocumentBillID uniqueidentifier NULL,
            CONSTRAINT PK_PortAliases PRIMARY KEY (ID),
            CONSTRAINT FK_PortAliases_Ports FOREIGN KEY (PortID) REFERENCES dbo.Ports(ID)
        );
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.PortAliases'), N'UX_PortAliases_Port_Hash', 'IndexID') IS NULL
        CREATE UNIQUE INDEX UX_PortAliases_Port_Hash ON dbo.PortAliases(PortID, AliasHash);
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.PortAliases'), N'IX_PortAliases_Hash_Active', 'IndexID') IS NULL
        CREATE INDEX IX_PortAliases_Hash_Active ON dbo.PortAliases(AliasHash, IsActive) INCLUDE (PortID, NormalizedAlias, Alias);

    -- -------------------------------------------------------------------------------------------------
    -- 7. ContainerTypeAliases: container-type names learnt the same way, at final reference confirmation.
    -- -------------------------------------------------------------------------------------------------
    IF OBJECT_ID(N'dbo.ContainerTypeAliases', N'U') IS NULL
        CREATE TABLE dbo.ContainerTypeAliases
        (
            ID bigint IDENTITY(1,1) NOT NULL,
            ContainerTypeID int NOT NULL,
            Alias nvarchar(500) NOT NULL,
            NormalizedAlias nvarchar(500) NOT NULL,
            AliasHash binary(32) NOT NULL,
            IsActive bit NOT NULL CONSTRAINT DF_ContainerTypeAliases_IsActive DEFAULT (1),
            CreatedBy int NOT NULL,
            CreatedAt datetime2(7) NOT NULL CONSTRAINT DF_ContainerTypeAliases_CreatedAt DEFAULT (SYSDATETIME()),
            SourceAIDocumentBillID uniqueidentifier NULL,
            CONSTRAINT PK_ContainerTypeAliases PRIMARY KEY (ID),
            CONSTRAINT FK_ContainerTypeAliases_ContainerTypes FOREIGN KEY (ContainerTypeID) REFERENCES dbo.ContainerTypes(ID),
            CONSTRAINT CK_ContainerTypeAliases_Name CHECK (LEN(NormalizedAlias) > 0),
            CONSTRAINT CK_ContainerTypeAliases_Hash CHECK (AliasHash = CONVERT(binary(32), HASHBYTES('SHA2_256', NormalizedAlias)))
        );
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.ContainerTypeAliases'), N'UX_ContainerTypeAliases_Type_Hash', 'IndexID') IS NULL
        CREATE UNIQUE INDEX UX_ContainerTypeAliases_Type_Hash ON dbo.ContainerTypeAliases(ContainerTypeID, AliasHash);
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.ContainerTypeAliases'), N'IX_ContainerTypeAliases_Hash_Active', 'IndexID') IS NULL
        CREATE INDEX IX_ContainerTypeAliases_Hash_Active ON dbo.ContainerTypeAliases(AliasHash, IsActive)
            INCLUDE (ContainerTypeID, NormalizedAlias, Alias);

    -- -------------------------------------------------------------------------------------------------
    -- 8. Supports phase 3's transactional duplicate-house check.
    -- -------------------------------------------------------------------------------------------------
    IF INDEXPROPERTY(OBJECT_ID(N'dbo.Operations'), N'IX_Operations_BillWorkflow_HouseNumber', 'IndexID') IS NULL
        EXEC (N'CREATE INDEX IX_Operations_BillWorkflow_HouseNumber ON dbo.Operations(HouseNumber) INCLUDE (ID, MasterOperationID) WHERE BLType = 2;');

    IF @KitDbUser IS NOT NULL
    BEGIN
        IF DATABASE_PRINCIPAL_ID(@KitDbUser) IS NULL
            THROW 50001, 'KitDbUser does not exist in this company database. Create or select the correct database user.', 1;
        DECLARE @GrantSql nvarchar(max) = N'GRANT SELECT ON dbo.DocAiIdentity TO ' + QUOTENAME(@KitDbUser) + N';';
        EXEC sys.sp_executesql @GrantSql;
    END
    ELSE
        PRINT 'The site''s database user needs SELECT on dbo.DocAiIdentity unless it already has db_datareader/db_owner.';

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;


-- -----------------------------------------------------------------------------------------------------
-- 9. Result
-- -----------------------------------------------------------------------------------------------------
EXEC sys.sp_executesql N'SELECT ProductCode, TenantCode, ConsumerCode FROM dbo.DocAiIdentity ORDER BY ProductCode;';
PRINT 'AI document tables are ready.';
