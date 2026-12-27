-- Scale-out support (2026-12-27): shared security / throttling state for every API instance.
-- Run ONCE as an admin login (sa / db owner) on each database (local WahSpices, live db82136).
-- Until it exists the API falls back to per-process memory (works, but state isn't shared or kept across restarts).
SET QUOTED_IDENTIFIER ON;
GO
IF OBJECT_ID(N'dbo.SharedState', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SharedState (
        [Key]      NVARCHAR(200) NOT NULL CONSTRAINT PK_SharedState PRIMARY KEY,
        [Value]    NVARCHAR(MAX) NULL,
        ExpiresAt  DATETIME2     NOT NULL
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SharedState_ExpiresAt')
    CREATE INDEX IX_SharedState_ExpiresAt ON dbo.SharedState (ExpiresAt);
GO
-- The app's least-privilege login needs read/write on this table only (skip if the app login owns the DB).
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'wahspices_app')
    GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.SharedState TO wahspices_app;
GO
