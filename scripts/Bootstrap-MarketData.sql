-- Run in an administrator SQL session connected to RINAI\SQLEXPRESS.
-- First run Prepare-MarketDataStorage.ps1 on this computer.
-- One batch: any guard failure prevents all subsequent statements.
USE [master];
IF CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 50000, 'Connect to RINAI\SQLEXPRESS before running this script.', 1;
IF IS_SRVROLEMEMBER('sysadmin') <> 1
    THROW 50001, 'This one-time bootstrap requires an existing SQL administrator session.', 1;
IF DB_ID(N'MarketData') IS NULL
BEGIN
    EXEC(N'CREATE DATABASE [MarketData]
      ON PRIMARY (NAME=N''MarketData'', FILENAME=N''D:\Dream Alpha\Market Data\Data\SqlServer\MarketData.mdf'', SIZE=64MB, FILEGROWTH=64MB)
      LOG ON (NAME=N''MarketData_log'', FILENAME=N''D:\Dream Alpha\Market Data\Data\SqlServer\MarketData_log.ldf'', SIZE=32MB, FILEGROWTH=64MB)');
    ALTER DATABASE [MarketData] SET RECOVERY SIMPLE;
END;
IF EXISTS (SELECT 1 FROM sys.master_files WHERE database_id=DB_ID(N'MarketData')
           AND physical_name NOT LIKE N'D:\Dream Alpha\Market Data\Data\SqlServer\%')
    THROW 50002, 'Existing MarketData files are outside the selected D: directory. No files were moved.', 1;
ALTER DATABASE [MarketData] SET AUTO_CLOSE OFF;
IF SUSER_ID(N'RINAI\sachin') IS NULL
    CREATE LOGIN [RINAI\sachin] FROM WINDOWS;
EXEC(N'USE [MarketData];
IF USER_ID(N''RINAI\sachin'') IS NULL
    CREATE USER [RINAI\sachin] FOR LOGIN [RINAI\sachin];
IF IS_ROLEMEMBER(N''db_owner'', N''RINAI\sachin'') <> 1
    ALTER ROLE [db_owner] ADD MEMBER [RINAI\sachin];
SELECT DB_NAME() AS DatabaseName, name, physical_name FROM sys.database_files;');
