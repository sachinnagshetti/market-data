using System;
using System.Collections;
using KiteConnect;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KiteConnectTest
{
    [TestClass]
    public class HistoricalTimestampTest
    {
        [TestMethod]
        public void HistoricalPreservesProviderOffsetAndExchangeClock()
        {
            var candle = new Historical(new ArrayList { "2026-11-27T09:15:00+0530", 100m, 102m, 99m, 101m, 42UL });
            Assert.AreEqual(new DateTimeOffset(2026, 11, 27, 9, 15, 0, TimeSpan.FromMinutes(330)), candle.TimeStampOffset);
            Assert.AreEqual(TimeSpan.FromMinutes(330), candle.TimeStampOffset.Offset);
            Assert.AreEqual(new DateTime(2026, 11, 27, 9, 15, 0), candle.TimeStamp);
            Assert.AreEqual(DateTimeKind.Unspecified, candle.TimeStamp.Kind);
            Assert.IsNull(candle.OpenInterest);
            Assert.AreEqual(0UL, candle.OI);
        }

        [TestMethod]
        public void HistoricalDistinguishesMissingOpenInterestFromZero()
        {
            var candle = new Historical(new ArrayList { "2026-11-27T03:45:00Z", 100m, 102m, 99m, 101m, 42UL, 0UL });
            Assert.AreEqual(new DateTime(2026, 11, 27, 9, 15, 0), candle.TimeStamp);
            Assert.AreEqual((ulong?)0, candle.OpenInterest);
            Assert.AreEqual(0UL, candle.OI);
        }

        [TestMethod]
        public void HistoricalUnzonedLegacyTimestampUsesExchangeTimezone()
        {
            var candle = new Historical(new ArrayList { "2026-11-27 09:15:00", 100m, 102m, 99m, 101m, 42UL, 10UL });
            Assert.AreEqual(TimeSpan.FromMinutes(330), candle.TimeStampOffset.Offset);
            Assert.AreEqual((ulong?)10, candle.OpenInterest);
            Assert.AreEqual(10UL, candle.OI);
        }
    }
}
