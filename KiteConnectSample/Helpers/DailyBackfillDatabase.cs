using System;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample.Helpers;

/// <summary>Dedicated connection settings for the explicitly selected daily batch.</summary>
public static class DailyBackfillDatabase
{
    public static AppDbContext CreateContext() => CreateContext(AppConfig.ConnectionString);

    // The overload permits offline inspection without changing process environment.
    public static AppDbContext CreateContext(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(builder.InitialCatalog, "MarketData", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The daily backfill must explicitly target MarketData.");
        builder.ConnectTimeout = Math.Max(30, builder.ConnectTimeout);
        builder.ApplicationName = "DreamAlpha.MarketData.DailyBackfill";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(builder.ConnectionString, sql => sql.CommandTimeout(90)).Options;
        return new AppDbContext(options);
    }
}
