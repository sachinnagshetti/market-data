using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using KiteConnect;
using KiteConnectSample.Helpers;
using KiteConnectSample.Helpers.Reader.ZerodhaReader;
using KiteConnectSample.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class DailyBackfillTests
{
    [TestMethod]
    public void FrozenDailyRangeSharedPacingAndCompletedResumeAreVerifiedWithoutRefetch()
    {
        using var fixture = new Fixture(2);
        var report = fixture.Run();
        Assert.AreEqual(0, report.ExitCode);
        Assert.AreEqual(2, report.Completed);
        Assert.AreEqual(new DateTimeOffset(2025, 12, 5, 0, 0, 0, TimeSpan.FromMinutes(330)), fixture.Requests[0].FromInclusive);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 5, 23, 59, 59, TimeSpan.FromMinutes(330)), fixture.Requests[0].ToInclusive);
        Assert.IsTrue(fixture.Starts[1] - fixture.Starts[0] >= TimeSpan.FromMilliseconds(500));
        Assert.AreEqual(4, fixture.Rows.Count);
        report = fixture.Run();
        Assert.AreEqual(2, report.Completed);
        Assert.AreEqual(2, fixture.Requests.Count);
        Assert.IsTrue(fixture.Readbacks >= 4);
        var item = fixture.State().Items[0];
        StringAssert.Contains(File.ReadAllText(item.ReceiptPath), "not a raw HTTP response");
        Assert.AreEqual(ulong.MaxValue, fixture.Rows.Values.First().Volume);
        Assert.IsNull(fixture.Rows.Values.First().OI);
    }

    [TestMethod]
    public void PilotLimitResumesTheSameManifestAndNeverRedownloadsCompletedItems()
    {
        using var fixture = new Fixture(3);
        var report = fixture.Run(maxStocks: 1);
        Assert.AreEqual("paused_after_limit", report.Status);
        Assert.AreEqual(1, report.Completed);
        var manifest = File.ReadAllBytes(Path.Combine(fixture.Batch, "manifest.json"));
        report = fixture.Run();
        Assert.AreEqual(3, report.Completed);
        Assert.AreEqual(3, fixture.Requests.Count);
        CollectionAssert.AreEqual(manifest, File.ReadAllBytes(Path.Combine(fixture.Batch, "manifest.json")));
    }

    [TestMethod]
    public void RepresentativePilotIncludesReadyMainboardSmeAndBseThenResumesOriginalOrder()
    {
        using var fixture = new Fixture(6);
        fixture.Stocks[3] = fixture.Stocks[3] with { Symbol = "TEST4-SM", LotSize = 100 };
        fixture.Instruments[4].TradingSymbol = "TEST4-SM";
        fixture.Instruments[4].LotSize = 100;
        fixture.Stocks[4] = fixture.Stocks[4] with { Exchange = "BSE" };
        fixture.Instruments[5].Exchange = fixture.Instruments[5].Segment = "BSE";
        fixture.WriteUniverse(s => s.InstrumentId == 1 ? "review_hold" : null);

        var report = fixture.Run(maxStocks: 3);
        Assert.AreEqual("paused_after_limit", report.Status);
        CollectionAssert.AreEqual(new[] { 2, 4, 5 }, fixture.Requests.Select(r => r.Instrument.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4, 5, 6 }, fixture.Manifest().Members.Select(m => m.Instrument.InstrumentId).ToArray());
        var manifest = File.ReadAllBytes(Path.Combine(fixture.Batch, "manifest.json"));
        report = fixture.Run();
        Assert.AreEqual(5, report.Completed);
        Assert.AreEqual(1, report.Held);
        CollectionAssert.AreEqual(new[] { 2, 4, 5, 3, 6 }, fixture.Requests.Select(r => r.Instrument.Id).ToArray());
        Assert.AreEqual(5, fixture.Requests.Select(r => r.Instrument.Id).Distinct().Count());
        CollectionAssert.AreEqual(manifest, File.ReadAllBytes(Path.Combine(fixture.Batch, "manifest.json")));
    }

    [TestMethod]
    public void UnlimitedRunKeepsFrozenMemberOrderAcrossListingCategories()
    {
        using var fixture = new Fixture(4);
        fixture.Stocks[2] = fixture.Stocks[2] with { LotSize = 100 };
        fixture.Stocks[3] = fixture.Stocks[3] with { Exchange = "BSE" };
        fixture.Instruments[4].Exchange = fixture.Instruments[4].Segment = "BSE";
        fixture.WriteUniverse();
        Assert.AreEqual(4, fixture.Run().Completed);
        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, fixture.Requests.Select(r => r.Instrument.Id).ToArray());
    }

    [TestMethod]
    public void SourceChangeOrDateChangeCannotResumeFrozenBatch()
    {
        using var fixture = new Fixture(1);
        fixture.Run();
        Assert.ThrowsExactly<InvalidDataException>(() => fixture.Runner().Run(fixture.Options() with { To = new DateOnly(2026, 12, 4) }));
        File.AppendAllText(fixture.Universe, "\n"); fixture.RefreshReceipt();
        Assert.ThrowsExactly<InvalidDataException>(() => fixture.Run());
        Assert.AreEqual(1, fixture.Requests.Count);
    }

    [TestMethod]
    public void SqlCommitBeforeCheckpointFailureIsSafelyReplayedOnResume()
    {
        using var fixture = new Fixture(1);
        bool first = true;
        fixture.CheckpointHook = _ => { if (first) { first = false; throw new IOException("simulated crash after SQL commit"); } };
        var report = fixture.Run();
        Assert.AreEqual("checkpoint_failed", report.Status);
        Assert.AreEqual(2, fixture.Rows.Count);
        Assert.AreEqual(1, report.Failed);
        report = fixture.Run();
        Assert.AreEqual(1, report.Completed);
        Assert.AreEqual(2, fixture.Upserts);
        Assert.AreEqual(2, fixture.Rows.Count);
        Assert.AreEqual(2, Directory.GetFiles(Path.Combine(fixture.Batch, "receipts", "1")).Length);
    }

    [TestMethod]
    public void ChangedSqlReadbackRequiresExplicitRetryAndPreservesOtherRows()
    {
        using var fixture = new Fixture(1);
        fixture.Run();
        fixture.Rows[(1, new DateTime(2025, 12, 5))].Close = 109m;
        var report = fixture.Run();
        Assert.AreEqual(1, report.Failed);
        Assert.AreEqual("verification_failed", fixture.State().Items.Single().Status);
        Assert.AreEqual(1, fixture.Requests.Count);
        report = fixture.Run(retryFailed: true);
        Assert.AreEqual(1, report.Completed);
        Assert.AreEqual(2, fixture.Requests.Count);
        Assert.AreEqual(101.123456m, fixture.Rows[(1, new DateTime(2025, 12, 5))].Close);
    }

    [TestMethod]
    public void StartupBackendReadFailureStopsImmediatelyWithoutDowngradingCompletedCheckpoint()
    {
        using var fixture = new Fixture(2);
        Assert.AreEqual(2, fixture.Run().Completed);
        var checkpoint = File.ReadAllBytes(Path.Combine(fixture.Batch, "status.json"));
        int requests = fixture.Requests.Count, readbacks = fixture.Readbacks;
        fixture.ReadbackFailure = new SimulatedBackendReadException();
        Assert.ThrowsExactly<SimulatedBackendReadException>(() => fixture.Run());
        Assert.AreEqual(requests, fixture.Requests.Count);
        Assert.AreEqual(readbacks + 1, fixture.Readbacks);
        CollectionAssert.AreEqual(checkpoint, File.ReadAllBytes(Path.Combine(fixture.Batch, "status.json")));
        Assert.IsTrue(fixture.State().Items.All(i => i.Status == "completed"));
    }

    [TestMethod]
    public void BackendReadFailureAfterNewCommitCheckpointsFailureAndReplaysSafely()
    {
        using var fixture = new Fixture(1);
        fixture.ReadbackFailure = new SimulatedBackendReadException();
        var report = fixture.Run();
        Assert.AreEqual("checkpoint_failed", report.Status);
        Assert.AreEqual(1, report.ExitCode);
        Assert.AreEqual(1, fixture.Requests.Count);
        Assert.AreEqual(1, fixture.Upserts);
        Assert.AreEqual(2, fixture.Rows.Count);
        fixture.ReadbackFailure = null;
        Assert.AreEqual(1, fixture.Run().Completed);
        Assert.AreEqual(2, fixture.Requests.Count);
        Assert.AreEqual(2, fixture.Rows.Count);
    }

    [TestMethod]
    public void MissingAuthenticationCreatesAwaitingLoginCheckpointWithoutPromptOrFetch()
    {
        using var fixture = new Fixture(2);
        fixture.Authentication = false;
        var report = fixture.Run();
        Assert.AreEqual("awaiting_login", report.Status);
        Assert.AreEqual(2, report.ExitCode);
        Assert.AreEqual(0, fixture.Requests.Count);
        fixture.Authentication = true;
        Assert.AreEqual(2, fixture.Run().Completed);
    }

    [TestMethod]
    public void TokenFailureStopsAllStocksAndResumesAfterLogin()
    {
        using var fixture = new Fixture(2);
        bool first = true;
        fixture.FetchOverride = r => { if (first) { first = false; throw new TokenException("expired"); } return fixture.Candles(r); };
        var report = fixture.Run();
        Assert.AreEqual("awaiting_login", report.Status);
        Assert.AreEqual(1, fixture.Requests.Count);
        Assert.AreEqual(0, fixture.Upserts);
        Assert.AreEqual(2, fixture.Run().Completed);
        Assert.AreEqual(3, fixture.Requests.Count);
    }

    [TestMethod]
    public void IndividualInputFailureContinuesOtherStocksAndNeedsRetryFlag()
    {
        using var fixture = new Fixture(2);
        bool fail = true;
        fixture.FetchOverride = r => { if (r.Instrument.Id == 1 && fail) throw new InputException("unavailable stock"); return fixture.Candles(r); };
        var report = fixture.Run();
        Assert.AreEqual(1, report.Failed);
        Assert.AreEqual(1, report.Completed);
        fixture.Run(); Assert.AreEqual(2, fixture.Requests.Count);
        fail = false;
        report = fixture.Run(retryFailed: true);
        Assert.AreEqual(2, report.Completed);
        Assert.AreEqual(3, fixture.Requests.Count);
    }

    [TestMethod]
    public void TimeoutRetriesAndRetainsOneSourceReceiptPerSuccessfulWindow()
    {
        using var fixture = new Fixture(1);
        int attempts = 0;
        fixture.FetchOverride = r => { if (++attempts == 1) throw new TaskCanceledException("HTTP timeout"); return fixture.Candles(r); };
        Assert.AreEqual(1, fixture.Run().Completed);
        Assert.AreEqual(2, fixture.Requests.Count);
        Assert.AreEqual(1, fixture.Upserts);
        Assert.AreEqual(2, fixture.State().Items.Single().Attempts);
    }

    [TestMethod]
    public void ThreeLegacyAndThirteenRosterHoldsNeverFetchEvenWithRetryFailed()
    {
        using var fixture = new Fixture(17);
        fixture.WriteUniverse(i => i.InstrumentId <= 16 ? i.InstrumentId <= 3 ? "legacy_bse_unverified" : "roster_review" : null);
        var report = fixture.Run(retryFailed: true);
        Assert.AreEqual(16, report.Held);
        Assert.AreEqual(1, report.Completed);
        Assert.AreEqual(17, fixture.Requests.Single().Instrument.Id);
        Assert.AreEqual(16, fixture.Manifest().Members.Count(m => !m.SourceEligible));
        fixture.Run(retryFailed: true);
        Assert.AreEqual(1, fixture.Requests.Count);
    }

    [TestMethod]
    public void InactiveChangedOrNonCashMappingsHoldOnlyTheirOwnStocks()
    {
        using var fixture = new Fixture(4);
        fixture.Instruments[1].IsActive = false;
        fixture.Instruments[2].InstrumentToken = 999999;
        fixture.Instruments[3].Segment = "INDICES";
        var report = fixture.Run();
        Assert.AreEqual(3, report.Held);
        Assert.AreEqual(4, fixture.Requests.Single().Instrument.Id);
    }

    [TestMethod]
    public void EmptyShortAndCalendarEndBoundariesRemainExplicit()
    {
        using var fixture = new Fixture(3);
        fixture.FetchOverride = r => r.Instrument.Id == 1 ? Array.Empty<Historical>() : r.Instrument.Id == 2
            ? new[] { Fixture.Candle(r.FromInclusive.AddDays(100)) }
            : new[] { Fixture.Candle(r.FromInclusive), Fixture.Candle(r.ToInclusive.Date.AddDays(-1)) };
        var report = fixture.Run();
        Assert.AreEqual(3, report.Completed);
        Assert.AreEqual(1, report.Empty);
        Assert.AreEqual(1, report.ShortHistory);
        Assert.AreEqual(2, report.EndsBeforeRequestedTo);
        Assert.AreEqual("completed_with_review", report.Status);
        StringAssert.Contains(report.CoverageNote, "not certified");
    }

    [TestMethod]
    public void StopMarkerPausesAfterCurrentStockWithoutClearingMarker()
    {
        using var fixture = new Fixture(2);
        fixture.CheckpointHook = _ => File.WriteAllText(Path.Combine(fixture.Batch, "STOP_REQUESTED.json"), "{}");
        var report = fixture.Run();
        Assert.AreEqual("paused_by_user", report.Status);
        Assert.AreEqual(1, report.Completed);
        Assert.AreEqual(1, fixture.Requests.Count);
        Assert.IsTrue(File.Exists(Path.Combine(fixture.Batch, "STOP_REQUESTED.json")));
    }

    [TestMethod]
    public void GlobalAcquisitionLeasePreventsDifferentBatchDirectoriesFromRunningTogether()
    {
        using var fixture = new Fixture(1);
        using var lease = new FileStream(fixture.GlobalLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsExactly<IOException>(() => fixture.Runner().Run(fixture.Options() with { BatchDirectory = Path.Combine(fixture.Directory, "another-batch") }));
        Assert.AreEqual(0, fixture.Requests.Count);
    }

    [TestMethod]
    public void WindowsReaderWithoutDeleteSharingDoesNotFailACompletedCheckpoint()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("This regression exercises Windows file replacement sharing.");
        using var fixture = new Fixture(1);
        Task releaseReader = null;
        fixture.CheckpointHook = _ =>
        {
            var reader = new FileStream(Path.Combine(fixture.Batch, "status.json"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite); // Deliberately omit Delete, as Get-Content does.
            releaseReader = Task.Run(() => { Thread.Sleep(150); reader.Dispose(); });
        };
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var report = fixture.Run();
            Assert.AreEqual(1, report.Completed);
            Assert.AreEqual(0, report.ExitCode);
            Assert.AreEqual("completed", fixture.State().Items.Single().Status);
            Assert.AreEqual(1, fixture.Requests.Count);
            Assert.AreEqual(1, fixture.Upserts);
            Assert.IsTrue(elapsed.ElapsedMilliseconds >= 100, "The checkpoint should wait for the reader to release its sharing restriction.");
            Assert.AreEqual(0, System.IO.Directory.GetFiles(fixture.Batch, "*.tmp", SearchOption.AllDirectories).Length);
        }
        finally { releaseReader?.GetAwaiter().GetResult(); }
    }

    [TestMethod]
    public void MissingEligibilityAndUnapprovedProducerAreRejectedBeforeFetch()
    {
        using var fixture = new Fixture(1);
        File.WriteAllText(fixture.Universe, JsonSerializer.Serialize(fixture.Stocks)); fixture.RefreshReceipt();
        Assert.ThrowsExactly<InvalidDataException>(() => fixture.Run());
        fixture.WriteUniverse();
        File.WriteAllText(fixture.Universe + ".manifest.json", JsonSerializer.Serialize(new { producer = "other", output_sha256 = Fixture.Hash(File.ReadAllBytes(fixture.Universe)) }));
        Assert.ThrowsExactly<InvalidDataException>(() => fixture.Run());
        Assert.AreEqual(0, fixture.Requests.Count);
    }

    private sealed class SimulatedBackendReadException : System.Data.Common.DbException
    {
        public SimulatedBackendReadException() : base("simulated unavailable database") { }
    }

    private sealed class Fixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "DreamAlphaDailyBackfill-" + Guid.NewGuid().ToString("N"));
        public string Universe => Path.Combine(Directory, "companies.json");
        public string Batch => Path.Combine(Directory, "batch");
        public string GlobalLock => Path.Combine(Directory, "global-acquisition.lock");
        public List<StockUniverseEntry> Stocks { get; } = new();
        public Dictionary<int, KiteInstrument> Instruments { get; } = new();
        public Dictionary<(int, DateTime), StocksHistoricalData> Rows { get; } = new();
        public List<HistoricalFetchRequest> Requests { get; } = new();
        public List<DateTimeOffset> Starts { get; } = new();
        public Func<HistoricalFetchRequest, IReadOnlyList<Historical>> FetchOverride;
        public Action<string> CheckpointHook = _ => { };
        public Exception ReadbackFailure;
        public bool Authentication = true;
        public int Upserts, Readbacks;
        private DateTimeOffset now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        public Fixture(int count)
        {
            System.IO.Directory.CreateDirectory(Directory);
            foreach (int id in Enumerable.Range(1, count))
            {
                Stocks.Add(new(id, 1000 + id, id, "TEST" + id, "Test " + id, "NSE", "TESTISIN" + id, 1, 0.05m));
                Instruments[id] = new KiteInstrument { Id = id, InstrumentToken = 1000 + id, ExchangeToken = id, Exchange = "NSE", TradingSymbol = "TEST" + id, IsActive = true, InstrumentType = "EQ", Segment = "NSE" };
            }
            WriteUniverse();
        }
        public void WriteUniverse(Func<StockUniverseEntry, string> hold = null)
        {
            File.WriteAllText(Universe, JsonSerializer.Serialize(Stocks.Select(s => new CompanyUniverseEntry(s, hold?.Invoke(s) == null, hold?.Invoke(s)))));
            File.WriteAllText(Universe + ".review.json", "{}"); RefreshReceipt();
        }
        public void RefreshReceipt() => File.WriteAllText(Universe + ".manifest.json", JsonSerializer.Serialize(new
        {
            producer = "DreamAlpha.MarketData.CompanyUniverseExporter/v1", output_sha256 = Hash(File.ReadAllBytes(Universe)), review_sha256 = Hash(File.ReadAllBytes(Universe + ".review.json"))
        }));
        public DailyBackfillOptions Options() => new(Universe, new DateOnly(2025, 12, 5), new DateOnly(2026, 12, 5), Batch);
        public DailyBackfillReport Run(bool retryFailed = false, int? maxStocks = null) => Runner().Run(Options() with { RetryFailed = retryFailed, MaxStocks = maxStocks });
        public DailyBackfillRunner Runner() => new(new DailyBackfillDependencies
        {
            AcquisitionLockPath = GlobalLock,
            LoadInstruments = ids => Instruments.Values.Where(i => ids.Contains(i.Id)).ToList(),
            HasAuthentication = () => Authentication,
            UtcNow = () => now, Delay = duration => now += duration,
            BeforeCheckpoint = stage => CheckpointHook(stage),
            Fetch = request => { Requests.Add(request); Starts.Add(now); return FetchOverride?.Invoke(request) ?? Candles(request); },
            Upsert = rows => { Upserts++; foreach (var row in rows) Rows[(row.InstrumentId, row.TimeStamp)] = row; },
            ReadDaily = (id, from, to) => { Readbacks++; if (ReadbackFailure != null) throw ReadbackFailure; return Rows.Values.Where(r => r.InstrumentId == id && r.TimeStamp >= from && r.TimeStamp <= to).OrderBy(r => r.TimeStamp).ToList(); }
        });
        public IReadOnlyList<Historical> Candles(HistoricalFetchRequest request) => new[] { Candle(request.FromInclusive), Candle(request.ToInclusive.Date) };
        public static Historical Candle(DateTime instant) => Candle(new DateTimeOffset(DateTime.SpecifyKind(instant, DateTimeKind.Unspecified), TimeSpan.FromMinutes(330)));
        public static Historical Candle(DateTimeOffset instant) => new(new ArrayList { instant.ToString("o", CultureInfo.InvariantCulture), 100m, 110m, 90m, 101.123456m, ulong.MaxValue });
        public DailyBackfillState State() => JsonSerializer.Deserialize<DailyBackfillState>(File.ReadAllText(Path.Combine(Batch, "status.json")))!;
        public DailyBackfillManifest Manifest() => JsonSerializer.Deserialize<DailyBackfillManifest>(File.ReadAllText(Path.Combine(Batch, "manifest.json")))!;
        public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        public void Dispose() => System.IO.Directory.Delete(Directory, true);
    }
}
