-- Optional full physical/logical database check. Run separately while idle.
USE [MarketData];
GO
DBCC CHECKDB ([MarketData]) WITH NO_INFOMSGS, DATA_PURITY, MAXDOP = 1;
