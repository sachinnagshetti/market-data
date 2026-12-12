-- Database-owner repair for the frequently accessed local candle store.
-- No server-wide settings or other databases are changed.
USE [MarketData];
IF CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 50000, 'Connect to RINAI\SQLEXPRESS before running this script.', 1;
IF DB_NAME() <> N'MarketData'
    THROW 50001, 'This script only targets MarketData.', 1;
ALTER DATABASE [MarketData] SET AUTO_CLOSE OFF;
SELECT name, is_auto_close_on, is_auto_shrink_on
FROM sys.databases WHERE name=N'MarketData';
