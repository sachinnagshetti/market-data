using KiteConnectSample.Helpers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class DailyBackfillDatabaseTests
{
    [DataTestMethod]
    [DataRow(5, 30)]
    [DataRow(15, 30)]
    [DataRow(30, 30)]
    [DataRow(60, 60)]
    [DataRow(120, 120)]
    public void BatchConnectionUsesLongerBoundedTimeoutAndDedicatedApplicationNameWithoutOpeningSql(int configured, int expected)
    {
        using var db = DailyBackfillDatabase.CreateContext($"Server=localhost;Database=MarketData;Integrated Security=True;Connect Timeout={configured}");
        var connection = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        Assert.AreEqual("MarketData", connection.InitialCatalog);
        Assert.AreEqual(expected, connection.ConnectTimeout);
        Assert.AreEqual("DreamAlpha.MarketData.DailyBackfill", connection.ApplicationName);
        Assert.AreEqual(90, db.Database.GetCommandTimeout());
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }

    [DataTestMethod]
    [DataRow("master")]
    [DataRow("OtherDatabase")]
    [DataRow("")]
    public void BatchFactoryRejectsAnImplicitOrDifferentDatabase(string database)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => DailyBackfillDatabase.CreateContext(
            $"Server=localhost;Database={database};Integrated Security=True"));
    }
}
