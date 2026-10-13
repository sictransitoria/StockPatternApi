using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using StockPatternApi.Helpers;
using StockPatternApi.Models;

namespace StockPatternApi.Services;

public sealed class ScanOptions
{
    /// <summary>If null or empty, uses <see cref="StockSymbols.DistinctOrdered"/>.</summary>
    public IReadOnlyList<string>? Tickers { get; set; }

    /// <summary>Sessions lookback used as DateTime.UtcNow.Date.AddDays(-(Lookback + 50)) for Yahoo fetch start.</summary>
    public int Lookback { get; set; } = 12;

    /// <summary>When true, write StockPatternAPIBotResults.json and clear prior result artifacts.</summary>
    public bool WriteJson { get; set; }

    /// <summary>
    /// When false, persist/publish results but skip SendSummaryEmail.
    /// Default true preserves WeekdayScan 4:30 PM ET email behavior.
    /// Also forced false when env SPA_SKIP_EMAIL=1/true.
    /// </summary>
    public bool SendEmail { get; set; } = true;
}

public sealed class ScanResult
{
    public List<StockSetups> Setups { get; init; } = [];
    public int InsertedCount { get; init; }
    public int DuplicateCount { get; init; }
    public List<ScanError> Errors { get; init; } = [];
    public string? OutPath { get; init; }
    /// <summary>Raw detector hits before quality publish filters (deduped by ticker+day).</summary>
    public int RawSetupCount { get; init; }
}

public sealed class ScanError
{
    public string Ticker { get; init; } = "";
    public string Error { get; init; } = "";
}

/// <summary>
/// Shared StockPatternAPIBot scan pipeline: Yahoo 30m bars, blue-chip universe,
/// 5-session as-of detect, quality publish filters, SPA_StockSetups persist, email.
/// </summary>
public sealed class StockPatternScanService
{
    private const int AsOfSessionCount = 5;
    private const int FormingMaxAgeSessions = 2;
    private const int PublishCap = 15;
    private const double FormingMinRewardToRisk = 2.0;
    private const double BreakoutMinVolumeVsMa = 1.5;
    private const int WashoutLookbackMinSessions = 8;
    private const int WashoutLookbackMaxSessions = 12;
    private const double WashoutMinAtrMult = 1.5;
    private const double WashoutMinPct = 0.015;
    // B watchlist tier: 1.5 <= R:R < 2 publishes as "B ..." (never A+/Good). R:R >= 2 keeps A+/Good.
    private const double WatchlistMinRewardToRisk = 1.5;
    // Washout reclaim level: close above 38.2% retrace of the washout range (was 50% midpoint).
    private const double WashoutReclaimRetrace = 0.382;
    // Uptrend context (pullback in uptrend): daily close > rising 50-day SMA and wedge low above it.
    private const int UptrendSmaPeriod = 50;
    private const int UptrendSmaSlopeSessions = 10;
    private const int WedgeLookbackBars = 16; // matches WedgePatternDetector.Lookback

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IConfiguration _configuration;
    private readonly HttpClient _http;
    private readonly EmailService _email;

    public StockPatternScanService(
        IConfiguration configuration,
        HttpClient httpClient,
        EmailService? emailService = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _email = emailService ?? new EmailService();

        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StockPatternAPIBotScan", "1.0"));
        if (_http.Timeout == Timeout.InfiniteTimeSpan || _http.Timeout == TimeSpan.Zero)
            _http.Timeout = TimeSpan.FromSeconds(30);
    }


    /// <summary>
    /// Standalone factory for CLI (--stockpatternapibot-scan) without a web host.
    /// Caller owns and should dispose the returned HttpClient if desired; service does not dispose it.
    /// </summary>
    public static (StockPatternScanService Service, HttpClient Http) CreateStandalone()
    {
        var configuration = BuildConfiguration();
        var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StockPatternAPIBotScan", "1.0"));
        var service = new StockPatternScanService(configuration, http, new EmailService());
        return (service, http);
    }

    public static IConfiguration BuildConfiguration() =>
        new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile(
                $"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json",
                optional: true,
                reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

    public static string GetResultsDirectory() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "StockPatternAPIBot"));

    public async Task<ScanResult> ScanAsync(ScanOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ScanOptions();
        var skipEmailEnv = Environment.GetEnvironmentVariable("SPA_SKIP_EMAIL");
        if (string.Equals(skipEmailEnv, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(skipEmailEnv, "true", StringComparison.OrdinalIgnoreCase))
            options.SendEmail = false;
            var noPersist = string.Equals(Environment.GetEnvironmentVariable("SPA_NO_PERSIST"), "1", StringComparison.OrdinalIgnoreCase);
            if (noPersist) { options.WriteJson = false; Console.WriteLine("SPA_NO_PERSIST=1: silent run (no DB writes, no results JSON)."); }
        var distinct = (options.Tickers != null && options.Tickers.Count > 0)
            ? options.Tickers.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t).ToArray()
            : StockSymbols.DistinctOrdered();

        string? outPath = null;
        if (options.WriteJson)
        {
            var outDir = GetResultsDirectory();
            outPath = Path.Combine(outDir, "StockPatternAPIBotResults.json");
            Directory.CreateDirectory(outDir);
            foreach (var file in Directory.EnumerateFiles(outDir, "StockPatternAPIBotResults*"))
                File.Delete(file);
        }

        StockPatternDbContext? dbContext = null;
        var unfinalizedTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            dbContext = CreateDbContext();
            var unfinalizedTickerList = await OpenSetupsQuery.Watchlist(dbContext)
                .AsNoTracking()
                .Select(s => s.Ticker)
                .ToListAsync(cancellationToken);
            unfinalizedTickers = unfinalizedTickerList.ToHashSet(StringComparer.OrdinalIgnoreCase);
            Console.WriteLine($"Database connected. Unfinalized tickers skipped={unfinalizedTickers.Count}.");
        }
        catch (Exception ex)
        {
            dbContext?.Dispose();
            dbContext = null;
            Console.WriteLine($"Database setup failed; continuing scan without DB persistence: {ex.Message}");
        }

        var allRawSetups = new List<StockSetups>();
        var allSetups = new List<StockSetups>();
        var coilCandidates = new List<(StockSetups Setup, double Score)>();
        var errors = new List<ScanError>();
        var lookbackStart = DateTime.UtcNow.Date.AddDays(-(options.Lookback + 50));

        Console.WriteLine(
            $"StockPatternAPIBot high-quality falling-wedge scan starting. Tickers={distinct.Length}. Interval=30m. As-of last {AsOfSessionCount} sessions. Publish cap={PublishCap}. Source=Yahoo chart API.");

        foreach (var ticker in distinct)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (unfinalizedTickers.Contains(ticker))
            {
                Console.WriteLine($"  {ticker}: skipped (unfinalized setup exists in database)");
                continue;
            }

            try
            {
                var history = await FetchYahoo30mAsync(_http, ticker, lookbackStart, cancellationToken);
                if (history.Count == 0)
                {
                    errors.Add(new ScanError { Ticker = ticker, Error = "no bars" });
                    Console.WriteLine($"  {ticker}: no bars");
                    continue;
                }

                var sessionDaysDesc = history.Select(h => h.Date.Date).Distinct().OrderByDescending(d => d).ToList();
                var asOfDays = sessionDaysDesc.Take(AsOfSessionCount).ToList();
                var latestTwoSessions = sessionDaysDesc.Take(FormingMaxAgeSessions).ToHashSet();
                var foundForTicker = new List<StockSetups>();

                foreach (var day in asOfDays)
                {
                    var asOf = history.Where(h => h.Date.Date <= day).ToList();
                    var setups = Algorithm.WedgePatternDetector.Detect(ticker, asOf, new HashSet<DateTime>());
                    if (setups.Count > 0)
                        foundForTicker.AddRange(setups);
                }

                var lastClose = history[^1].Close;

                // Failed-break drop for breakouts (keep forming setups for later gates).
                foundForTicker = foundForTicker
                    .Where(s => !IsBreakoutSignal(s.Signal) || lastClose >= s.BreakoutPrice)
                    .ToList();

                var dedupedRaw = DeduplicateByTickerDay(foundForTicker);
                allRawSetups.AddRange(dedupedRaw);

                var gated = dedupedRaw
                    .Where(s => PassesActionablePublishGate(s, lastClose, latestTwoSessions))
                    .Where(PassesBreakoutVolumeGate)
                    .ToList();

                // Context gate: washout-reclaim (38.2%) OR pullback in a daily uptrend.
                // Daily bars are fetched lazily, only when a candidate needs the uptrend check.
                var quality = new List<StockSetups>();
                List<GetHistoricalData>? daily = null;
                foreach (var candidate in gated)
                {
                    // Invalidated: latest close already below the stop - never publish/email.
                    if (lastClose < candidate.StopLoss)
                        continue;

                    if (!PassesWashoutReclaimGate(candidate, history, lastClose))
                    {
                        daily ??= await FetchYahooDailySafeAsync(_http, ticker, cancellationToken);
                        if (!PassesUptrendContextGate(candidate, history, daily))
                            continue;
                    }
                    ApplyWatchlistTier(candidate);
                    // B-tier falling wedges are never persisted or emailed (Michael, 2026-10-13).
                    if (candidate.Signal.StartsWith("B Falling Wedge", StringComparison.Ordinal))
                        continue;
                    // Label only (after all gates): close already through entry without breakout volume -> "Triggered", not "Setup".
                    if (!IsBreakoutSignal(candidate.Signal) && candidate.Close >= candidate.BreakoutPrice)
                        candidate.Signal = candidate.Signal.Replace("Setup", "Triggered");
                    quality.Add(candidate);
                }

                if (quality.Count > 0)
                {
                    var latest = quality.OrderByDescending(s => s.Date).First();
                    allSetups.AddRange(quality);
                    Console.WriteLine(
                        $"  {ticker}: raw={dedupedRaw.Count} published={quality.Count}, latest {latest.Signal} @ {latest.Date:u} close={latest.Close:F2} R:R={latest.RewardToRisk}");
                }
                else if (dedupedRaw.Count > 0)
                {
                    Console.WriteLine($"  {ticker}: raw={dedupedRaw.Count} published=0 (filtered by quality gates)");
                }
                else
                {
                    Console.WriteLine($"  {ticker}: no setup");
                }

                // Coil & Go (additional path): only when the falling-wedge path published nothing for this ticker today.
                if (!quality.Any(q => q.Date.Date == history[^1].Date.Date))
                {
                    var coil = DetectCoilAndGo(ticker, history);
                    if (coil != null)
                    {
                        daily ??= await FetchYahooDailySafeAsync(_http, ticker, cancellationToken);
                        ApplyCoilTier(coil.Value.Setup, daily);
                        coilCandidates.Add(coil.Value);
                        Console.WriteLine($"  {ticker}: {coil.Value.Setup.Signal} @ {coil.Value.Setup.Date:u} entry={coil.Value.Setup.BreakoutPrice:F2} stop={coil.Value.Setup.StopLoss:F2} target={coil.Value.Setup.TakeProfit:F2} R:R={coil.Value.Setup.RewardToRisk}");
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(new ScanError { Ticker = ticker, Error = ex.Message });
                Console.WriteLine($"  {ticker}: ERROR {ex.Message}");
            }

            await Task.Delay(60, cancellationToken);
        }

        var rawLatestSetups = DeduplicateByTickerDay(allRawSetups);
        var latestSetups = RankAndCapPublished(DeduplicateByTickerDay(allSetups), PublishCap);
        var coilTop = coilCandidates
            .OrderByDescending(c => c.Setup.Trend)
            .ThenBy(c => c.Score)
            .Select(c => c.Setup)
            .Where(c => !latestSetups.Any(s => s.Ticker.Equals(c.Ticker, StringComparison.OrdinalIgnoreCase)))
            .Take(CoilPublishCap)
            .ToList();
        Console.WriteLine($"Coil & Go: candidates={coilCandidates.Count} -> published={coilTop.Count} (cap {CoilPublishCap}).");
        latestSetups.AddRange(coilTop);

        Console.WriteLine(
            $"Quality filter: raw(deduped)={rawLatestSetups.Count} -> published={latestSetups.Count} (cap {PublishCap}).");

        if (options.WriteJson && outPath != null)
        {
            var payload = new
            {
                generatedAt = DateTime.Now,
                source = "StockPatternAPIBot via Yahoo Finance chart API (not Financial Modeling Prep)",
                pattern = "Falling Wedge (washout-reclaim >=38.2% OR pullback in daily uptrend [close > rising 50SMA, wedge low above it] + breakout vol>=1.5xMA + actionable window + failed-break)",
                interval = "30m",
                mode = $"as-of last {AsOfSessionCount} sessions; publish held Breakouts + A+/Good forming (last {FormingMaxAgeSessions} sessions) with R:R>={FormingMinRewardToRisk}; R:R {WatchlistMinRewardToRisk}-{FormingMinRewardToRisk} and soft-RR breakouts publish as B watchlist (never A+); rank Breakouts then Date then R:R; top {PublishCap}",
                tickerCount = distinct.Length,
                rawSetupCount = rawLatestSetups.Count,
                setupCount = latestSetups.Count,
                setups = latestSetups.Select(s => new
                {
                    s.Ticker,
                    s.Date,
                    s.Close,
                    s.High,
                    s.Low,
                    s.Volume,
                    s.VolMA,
                    s.Trend,
                    s.Setup,
                    s.Signal,
                    s.ResistanceLevel,
                    s.BreakoutPrice,
                    s.IsFinalized,
                    s.Compression,
                    s.HighSlope,
                    s.LowSlope,
                    s.SmoothedATR,
                    s.StopLoss,
                    s.TakeProfit,
                    s.RiskPerShare,
                    s.RewardPerShare,
                    s.RewardToRisk
                }),
                errors = errors.Select(e => new { ticker = e.Ticker, error = e.Error })
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(outPath, json, cancellationToken);
            Console.WriteLine($"Done. Raw={rawLatestSetups.Count}. Published={latestSetups.Count}. Wrote {outPath}");
        }
        else
        {
            Console.WriteLine($"Done. Raw={rawLatestSetups.Count}. Published={latestSetups.Count}.");
        }

        var inserted = 0;
        var duplicates = 0;
        var existingTickerDays = new HashSet<(string Ticker, DateTime Day)>();
        if (noPersist)
        {
            foreach (var s in latestSetups)
                Console.WriteLine($"DRYRUN {s.Ticker,-6} {s.Date:yyyy-MM-dd HH:mm} {s.Signal,-32} entry={s.BreakoutPrice:F2} stop={s.StopLoss:F2} target={s.TakeProfit:F2} R:R={s.RewardToRisk}");
            if (dbContext != null) await dbContext.DisposeAsync();
            dbContext = null;
        }
        if (dbContext != null)
        {
            try
            {
                var persistResult = await PersistSetupsAsync(dbContext, latestSetups, cancellationToken);
                inserted = persistResult.Inserted;
                duplicates = persistResult.Duplicates;
                existingTickerDays = persistResult.ExistingTickerDays;
                Console.WriteLine(
                    $"Database persistence complete. Inserted={persistResult.Inserted}; skipped duplicates={persistResult.Duplicates}.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Database persistence failed: {ex.Message}");
            }
            finally
            {
                await dbContext.DisposeAsync();
            }
        }

        if (options.SendEmail)
        {
            try
            {
                // Only NEW setups: skip any ticker+setup day already stored before this run.
                SendSummaryEmail(
                    latestSetups.Where(s => !existingTickerDays.Contains((s.Ticker.ToUpperInvariant(), s.Date.Date))),
                    DateTime.Now);
                Console.WriteLine("Email sent via EmailService to configured EMAIL_TO.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Email failed; scan results were still written: {ex.Message}");
            }
        }
        else
        {
            Console.WriteLine("Email suppressed (ScanOptions.SendEmail=false / SPA_SKIP_EMAIL). Results persisted without mailing.");
        }

        return new ScanResult
        {
            Setups = latestSetups,
            InsertedCount = inserted,
            DuplicateCount = duplicates,
            Errors = errors,
            OutPath = outPath,
            RawSetupCount = rawLatestSetups.Count
        };
    }

    public async Task EmailLatestResultsAsync(CancellationToken cancellationToken = default)
    {
        var outPath = Path.Combine(GetResultsDirectory(), "StockPatternAPIBotResults.json");
        if (!File.Exists(outPath))
            throw new FileNotFoundException($"StockPatternAPIBot results file was not found: {outPath}");

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outPath, cancellationToken));
        var root = document.RootElement;
        var setups = root.TryGetProperty("setups", out var setupsElement) && setupsElement.ValueKind == JsonValueKind.Array
            ? setupsElement.EnumerateArray()
                .Select(element => JsonSerializer.Deserialize<StockSetups>(element.GetRawText(), JsonOptions))
                .Where(setup => setup != null)
                .Cast<StockSetups>()
                .ToList()
            : [];
        var generatedAt = root.TryGetProperty("generatedAt", out var generatedAtElement)
                          && generatedAtElement.TryGetDateTime(out var parsedGeneratedAt)
            ? parsedGeneratedAt
            : DateTime.Now;

        try
        {
            await using var dbContext = CreateDbContext();
            var persistResult = await PersistSetupsAsync(dbContext, setups, cancellationToken);
            Console.WriteLine(
                $"Database persistence complete. Inserted={persistResult.Inserted}; skipped duplicates={persistResult.Duplicates}.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database persistence failed; continuing with email: {ex.Message}");
        }

        try
        {
            SendSummaryEmail(setups, generatedAt);
            Console.WriteLine("Email sent via EmailService to configured EMAIL_TO.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Email failed: {ex.Message}");
            throw;
        }
    }

    public async Task EmailOpenUnfinalizedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateDbContext();
        var setups = await OpenSetupsQuery.Watchlist(db)
            .AsNoTracking()
            .OrderByDescending(s => s.Date)
            .ThenByDescending(s => s.RewardToRisk)
            .ToListAsync(cancellationToken);
        // EMAIL path: same Eastern calendar day only (Watchlist itself stays 24h for UI).
        setups = setups.Where(s => OpenSetupsQuery.IsSameCalendarDayEt(s.Date)).ToList();
        Console.WriteLine($"Open unfinalized setups: {setups.Count}");
        foreach (var s in setups)
            Console.WriteLine($"  {s.Ticker} {s.Date:u} {s.Signal} R:R={s.RewardToRisk}");
        _email.SendSetupsDigest(setups, DateTime.Now, "Open unfinalized setups (watchlist)");
        Console.WriteLine("Email sent via EmailService to configured EMAIL_TO.");
    }
    private StockPatternDbContext CreateDbContext()
    {
        var connectionString = _configuration.GetConnectionString("StockPatternApi");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Connection string 'StockPatternApi' was not found in appsettings.json.");

        var options = new DbContextOptionsBuilder<StockPatternDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        return new StockPatternDbContext(options);
    }

    /// <summary>
    /// Insert the latest setup per ticker, skipping any ticker that already has a row for the same
    /// setup day (any bar that day, finalized or not) so re-detections never insert twice.
    /// </summary>
    private static async Task<(int Inserted, int Duplicates, HashSet<(string Ticker, DateTime Day)> ExistingTickerDays)> PersistSetupsAsync(
        StockPatternDbContext dbContext,
        IEnumerable<StockSetups> setups,
        CancellationToken cancellationToken = default)
    {
        var candidates = setups
            .GroupBy(s => s.Ticker, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(s => s.Date).First())
            .ToList();
        if (candidates.Count == 0)
            return (0, 0, []);

        var tickers = candidates.Select(s => s.Ticker).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var existing = await dbContext.SPA_StockSetups
            .AsNoTracking()
            .Where(s => tickers.Contains(s.Ticker))
            .Select(s => new { s.Ticker, s.Date })
            .ToListAsync(cancellationToken);
        var existingKeys = existing
            .Select(s => (Ticker: s.Ticker.ToUpperInvariant(), Day: s.Date.Date))
            .ToHashSet();

        var newRows = candidates
            .Where(s => !existingKeys.Contains((s.Ticker.ToUpperInvariant(), s.Date.Date)))
            .Select(CloneSetup)
            .ToList();
        if (newRows.Count > 0)
        {
            dbContext.SPA_StockSetups.AddRange(newRows);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return (newRows.Count, candidates.Count - newRows.Count, existingKeys);
    }

    private static StockSetups CloneSetup(StockSetups source) => new()
    {
        Ticker = source.Ticker,
        Date = source.Date,
        Close = source.Close,
        High = source.High,
        Low = source.Low,
        Volume = source.Volume,
        VolMA = source.VolMA,
        Trend = source.Trend,
        Setup = source.Setup,
        Signal = source.Signal,
        ResistanceLevel = source.ResistanceLevel,
        BreakoutPrice = source.BreakoutPrice,
        IsFinalized = source.IsFinalized,
        Compression = source.Compression,
        HighSlope = source.HighSlope,
        LowSlope = source.LowSlope,
        SmoothedATR = source.SmoothedATR,
        StopLoss = source.StopLoss,
        TakeProfit = source.TakeProfit,
        RiskPerShare = source.RiskPerShare,
        RewardPerShare = source.RewardPerShare,
        RewardToRisk = source.RewardToRisk
    };

    private void SendSummaryEmail(IEnumerable<StockSetups> setups, DateTime generatedAt)
    {
        // EMAIL only: setup bars within the last 24h (UI Watchlist has no age limit).
        setups = setups.Where(s => OpenSetupsQuery.IsWithinAgeWindow(s.Date, generatedAt));
        var list = setups.ToList();
        var orderedSetups = RankAndCapPublished(list.Where(s => !IsCoilSignal(s.Signal)), PublishCap)
            .Concat(list.Where(s => IsCoilSignal(s.Signal)).OrderByDescending(s => s.Trend).ThenByDescending(s => s.Date).Take(CoilPublishCap))
            .ToList();
        _email.SendSetupsDigest(orderedSetups, generatedAt);
    }


    // ---------------- Coil & Go (additional detection path; falling-wedge path unchanged) ----------------
    // Prior up-move, then tight converging consolidation on drying volume holding the 8/21 EMA cloud,
    // price still inside the consolidation. Entry = buy-stop above the upper line; stop = wedge low - 0.5 ATR;
    // target = max(1.5R, min(2R, 1.5x wedge height)). No flags in the last trading hour. Top 10 per scan.
    internal const string CoilSignalPrefix = "Coil & Go";
    private const int CoilPublishCap = 5;
    private const double CoilInsideAtr = 0.5;      // close may sit up to 0.5 ATR above the upper line
    private const double CoilMaxDryVol = 1.3;      // consolidation avg volume < 1.3x prior 20-bar MA
    private const int CoilPriorMoveBars = 40;      // prior up-move lookback (30m bars)
    private const double CoilPriorMoveMinVol = 0.6;
    private const double CoilPriorMoveMinAtr = 2.0;
    private const double CoilPriorMoveMinPct = 0.012;
    private const double CoilMaxRetrace = 0.2;     // consolidation low must hold above 20% of the prior move
    private static readonly int[] CoilWindows = [6, 8, 10, 12];

    internal static bool IsCoilSignal(string signal) =>
        signal.StartsWith(CoilSignalPrefix, StringComparison.OrdinalIgnoreCase);

    private static double[] Ema(IReadOnlyList<double> v, int n)
    {
        var o = new double[v.Count];
        if (v.Count == 0) return o;
        double k = 2.0 / (n + 1), e = v[0];
        for (int i = 0; i < v.Count; i++) { e = v[i] * k + e * (1 - k); o[i] = e; }
        return o;
    }

    private static (double Slope, double Intercept) Fit(IReadOnlyList<double> y)
    {
        int n = y.Count; double mx = (n - 1) / 2.0, my = y.Average(), num = 0, den = 0;
        for (int x = 0; x < n; x++) { num += (x - mx) * (y[x] - my); den += (x - mx) * (x - mx); }
        var s = den == 0 ? 0 : num / den;
        return (s, my - s * mx);
    }

    /// <summary>Latest-session Coil &amp; Go flag for a ticker (null if none). Score: lower ranks higher.</summary>
    internal static (StockSetups Setup, double Score)? DetectCoilAndGo(string ticker, IReadOnlyList<GetHistoricalData> b)
    {
        if (b.Count < 80) return null;
        var C = b.Select(x => x.Close).ToArray();
        var V = b.Select(x => (double)x.Volume).ToArray();
        var e8 = Ema(C, 8); var e21 = Ema(C, 21);
        var tr = new double[b.Count];
        tr[0] = b[0].High - b[0].Low;
        for (int i = 1; i < b.Count; i++)
            tr[i] = Math.Max(b[i].High - b[i].Low, Math.Max(Math.Abs(b[i].High - b[i - 1].Close), Math.Abs(b[i].Low - b[i - 1].Close)));
        var atr = Ema(tr, 14);
        var lastDay = b[^1].Date.Date;

        for (int i = b.Count - 1; i >= 0 && b[i].Date.Date == lastDay; i--)
        {
            if (b[i].Date.Hour >= 15) continue; // no last-hour flags
            foreach (var W in CoilWindows)
            {
                int ws = i - W + 1, ps = ws - CoilPriorMoveBars;
                if (ps - 20 < 0) continue;
                var hs = new double[W]; var ls = new double[W];
                for (int k = 0; k < W; k++) { hs[k] = b[ws + k].High; ls[k] = b[ws + k].Low; }
                var (hsl, hi) = Fit(hs); var (lsl, _) = Fit(ls);
                if (hs[0] <= ls[0]) continue;
                double tight = (hs[^1] - ls[^1]) / (hs[0] - ls[0]);
                if (!(hsl < 0 && lsl > hsl && tight < 0.8 && hs.TakeLast(3).Max() < hs.Take(3).Max())) continue;
                double upN = hsl * W + hi;
                if (C[i] >= upN + CoilInsideAtr * atr[i]) continue;

                double ilo = double.MaxValue, ihi = double.MinValue; int iloI = 0, ihiI = 0; double impVol = 0;
                for (int k = ps; k < ws; k++)
                {
                    if (b[k].Low < ilo) { ilo = b[k].Low; iloI = k; }
                    if (b[k].High > ihi) { ihi = b[k].High; ihiI = k; }
                    impVol += V[k];
                }
                double pole = ihi - ilo;
                if (!(ihiI > iloI && pole >= Math.Max(CoilPriorMoveMinAtr * atr[ws - 1], CoilPriorMoveMinPct * ihi))) continue;
                double ma = 0; for (int k = ws - 20; k < ws; k++) ma += V[k]; ma /= 20;
                if (ma <= 0 || impVol / CoilPriorMoveBars < CoilPriorMoveMinVol * ma) continue;
                double wl = ls.Min();
                if (wl < ilo + CoilMaxRetrace * pole || hs.Max() > ihi * 1.003) continue;
                double wv = 0; for (int k = ws; k <= i; k++) wv += V[k];
                if (wv / W / ma >= CoilMaxDryVol) continue;
                if (!(e8[i] > e21[i] || C[i] > e21[i])) continue;

                double entry = Math.Max(upN, C[i]) + 0.1 * atr[i];
                double stop = wl - 0.5 * atr[i];
                double risk = entry - stop;
                if (risk <= 0 || risk / entry > 0.05) continue;
                double wh = hs[0] - ls[0];
                double target = entry + Math.Max(1.5 * risk, Math.Min(2 * risk, 1.5 * wh));

                // Still actionable now: not stopped out and not already at target since the flag bar.
                bool dead = false;
                for (int k = i + 1; k < b.Count; k++)
                    if (b[k].Low <= stop || b[k].High >= target) { dead = true; break; }
                if (dead) continue;

                var setup = new StockSetups
                {
                    Ticker = ticker,
                    Date = b[i].Date,
                    Close = C[i],
                    High = b[i].High,
                    Low = b[i].Low,
                    Volume = b[i].Volume,
                    VolMA = Math.Round(ma, 2),
                    Trend = false,
                    Setup = true,
                    Signal = $"{CoilSignalPrefix} B",
                    ResistanceLevel = Math.Round(upN, 4),
                    BreakoutPrice = Math.Round(entry, 4),
                    IsFinalized = false,
                    Compression = Math.Round(1 - tight, 4),
                    HighSlope = Math.Round(hsl, 6),
                    LowSlope = Math.Round(lsl, 6),
                    SmoothedATR = Math.Round(atr[i], 4),
                    StopLoss = Math.Round(stop, 4),
                    TakeProfit = Math.Round(target, 4),
                    RiskPerShare = Math.Round(risk, 4),
                    RewardPerShare = Math.Round(target - entry, 4),
                    RewardToRisk = Math.Round((target - entry) / risk, 2)
                };
                // Rank: closer to breakout and stronger prior move first.
                double score = (upN - C[i]) / atr[i] - 0.3 * pole / atr[i];
                return (setup, score);
            }
        }
        return null;
    }

    /// <summary>Tier A when daily close &gt; rising 50-day SMA (vs 10 sessions earlier).</summary>
    internal static void ApplyCoilTier(StockSetups s, IReadOnlyList<GetHistoricalData> daily)
    {
        var closes = daily.Where(d => d.Date.Date < s.Date.Date).OrderBy(d => d.Date).Select(d => d.Close).ToList();
        closes.Add(s.Close);
        bool up = false;
        if (closes.Count >= UptrendSmaPeriod + UptrendSmaSlopeSessions)
        {
            var sma = closes.TakeLast(UptrendSmaPeriod).Average();
            var prior = closes.SkipLast(UptrendSmaSlopeSessions).TakeLast(UptrendSmaPeriod).Average();
            up = s.Close > sma && sma > prior;
        }
        s.Trend = up;
        s.Signal = $"{CoilSignalPrefix} {(up ? "A" : "B")}";
    }

    internal static bool IsBreakoutSignal(string signal) =>
        signal.Contains("Breakout", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSetupSignal(string signal) =>
        signal.Contains("Setup", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAPlusOrGood(string signal) =>
        signal.Contains("A+", StringComparison.OrdinalIgnoreCase)
        || signal.Contains("Good", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSoftRrSignal(string signal) =>
        signal.Contains("RR soft", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Publish actionable setups: held Breakouts or fresh A+/Good forming with R:R &gt;= 1.5.
    /// R:R 1.5-2 (and soft-RR breakouts) are relabeled B watchlist by <see cref="ApplyWatchlistTier"/>.
    /// OK-quality forming setups are dropped.
    /// </summary>
    internal static bool PassesActionablePublishGate(
        StockSetups setup,
        double latestFullSeriesClose,
        IReadOnlySet<DateTime> latestTwoSessionDays)
    {
        // Stale: signal-bar close already at/above the stored take-profit - never publish/email.
        if (setup.Close >= setup.TakeProfit)
            return false;

        if (IsBreakoutSignal(setup.Signal))
        {
            // Soft-RR breakouts may publish only as B watchlist (R:R >= 1.5) - never A+.
            if (setup.RewardToRisk < WatchlistMinRewardToRisk)
                return false;
            return latestFullSeriesClose >= setup.BreakoutPrice;
        }

        if (IsSetupSignal(setup.Signal))
        {
            if (setup.RewardToRisk < WatchlistMinRewardToRisk)
                return false;
            if (!IsAPlusOrGood(setup.Signal))
                return false; // drop OK
            return latestTwoSessionDays.Contains(setup.Date.Date);
        }

        return false;
    }

    internal static bool PassesBreakoutVolumeGate(StockSetups setup)
    {
        if (!IsBreakoutSignal(setup.Signal))
            return true;
        if (setup.VolMA <= 0)
            return false;
        return setup.Volume >= BreakoutMinVolumeVsMa * setup.VolMA;
    }

    /// <summary>
    /// Approximate Enhanced EM cloud washout-reclaim: tumble from recent swing high is OK;
    /// freefall with no reclaim (CVS-like) is rejected.
    /// </summary>
    internal static bool PassesWashoutReclaimGate(
        StockSetups setup,
        IReadOnlyList<GetHistoricalData> history,
        double latestFullSeriesClose)
    {
        var barsUpTo = history.Where(h => h.Date <= setup.Date).ToList();
        if (barsUpTo.Count == 0)
            return false;

        var sessions = barsUpTo
            .GroupBy(h => h.Date.Date)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var last = g.OrderByDescending(x => x.Date).First();
                return (
                    Date: g.Key,
                    High: g.Max(x => x.High),
                    Low: g.Min(x => x.Low),
                    Close: last.Close
                );
            })
            .ToList();

        var setupIdx = sessions.FindLastIndex(s => s.Date == setup.Date.Date);
        if (setupIdx < 0)
            setupIdx = sessions.Count - 1;
        if (setupIdx < 3)
            return false;

        var lookback = Math.Clamp(setupIdx, WashoutLookbackMinSessions, WashoutLookbackMaxSessions);
        var windowStart = Math.Max(0, setupIdx - lookback);
        var prior = sessions.Skip(windowStart).Take(setupIdx - windowStart).ToList();
        if (prior.Count < 3)
            return false;

        var swingHigh = prior[0].High;
        var swingHighDate = prior[0].Date;
        for (var i = 1; i < prior.Count; i++)
        {
            if (prior[i].High >= swingHigh)
            {
                swingHigh = prior[i].High;
                swingHighDate = prior[i].Date;
            }
        }

        var afterSwing = sessions
            .Where(s => s.Date > swingHighDate && s.Date <= setup.Date.Date)
            .ToList();
        if (afterSwing.Count == 0)
            return false;

        var washoutLow = afterSwing.Min(s => s.Low);
        var atr = setup.SmoothedATR > 0 ? setup.SmoothedATR : Math.Max(swingHigh * 0.01, 1e-6);
        var minDepth = Math.Max(WashoutMinAtrMult * atr, WashoutMinPct * swingHigh);
        var depth = swingHigh - washoutLow;
        if (depth < minDepth)
            return false;

        var reclaimLevel = washoutLow + WashoutReclaimRetrace * (swingHigh - washoutLow);
        _ = latestFullSeriesClose; // call-site compatibility

        // Washout-reclaim: price must be back above the 38.2% retrace of the washout range.
        // Freefall / cliff->base still under that level is rejected unless it is a pullback
        // in a daily uptrend (see PassesUptrendContextGate).
        var reclaim = setup.Close > reclaimLevel;
        return reclaim;
    }

    /// <summary>
    /// Pullback in uptrend: setup close above a rising daily 50-day SMA (vs 10 sessions earlier)
    /// and the wedge low (last 16 30m bars) holding above that SMA. Setup close stands in for
    /// the setup day's daily close.
    /// </summary>
    internal static bool PassesUptrendContextGate(
        StockSetups setup,
        IReadOnlyList<GetHistoricalData> history,
        IReadOnlyList<GetHistoricalData> daily)
    {
        var closes = daily
            .Where(d => d.Date.Date < setup.Date.Date)
            .OrderBy(d => d.Date)
            .Select(d => d.Close)
            .ToList();
        closes.Add(setup.Close);
        if (closes.Count < UptrendSmaPeriod + UptrendSmaSlopeSessions)
            return false;

        var sma = closes.TakeLast(UptrendSmaPeriod).Average();
        var smaPrior = closes.SkipLast(UptrendSmaSlopeSessions).TakeLast(UptrendSmaPeriod).Average();
        if (setup.Close <= sma || sma <= smaPrior)
            return false;

        var wedgeBars = history.Where(h => h.Date <= setup.Date).TakeLast(WedgeLookbackBars).ToList();
        if (wedgeBars.Count == 0)
            return false;
        return wedgeBars.Min(h => h.Low) > sma;
    }

    /// <summary>R:R below 2 (or soft-RR breakout) publishes as B watchlist - never A+/Good.</summary>
    internal static void ApplyWatchlistTier(StockSetups setup)
    {
        if (setup.RewardToRisk >= FormingMinRewardToRisk && !IsSoftRrSignal(setup.Signal))
            return;
        setup.Signal = IsBreakoutSignal(setup.Signal)
            ? "B Falling Wedge Breakout (RR soft)"
            : "B Falling Wedge Setup";
    }

    private static async Task<List<GetHistoricalData>> FetchYahooDailySafeAsync(
        HttpClient http,
        string ticker,
        CancellationToken cancellationToken)
    {
        try
        {
            return await FetchYahoo30mAsync(http, ticker, DateTime.MinValue, cancellationToken, interval: "1d", range: "1y");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"  {ticker}: daily bars unavailable for uptrend check ({ex.Message})");
            return [];
        }
    }

    private static List<StockSetups> DeduplicateByTickerDay(IEnumerable<StockSetups> setups) =>
        setups
            .GroupBy(s => new { s.Ticker, Day = s.Date.Date })
            .Select(g => g.OrderByDescending(x => x.Date).First())
            .ToList();

    /// <summary>Breakouts first, then Date desc, then RewardToRisk desc; optional cap.</summary>
    private static List<StockSetups> RankAndCapPublished(IEnumerable<StockSetups> setups, int cap) =>
        setups
            .OrderByDescending(s => IsBreakoutSignal(s.Signal))
            .ThenByDescending(s => s.Date)
            .ThenByDescending(s => s.RewardToRisk)
            .ThenBy(s => s.Ticker, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .ToList();

    private static async Task<List<GetHistoricalData>> FetchYahoo30mAsync(
        HttpClient http,
        string ticker,
        DateTime startDate,
        CancellationToken cancellationToken = default,
        string interval = "30m",
        string range = "1mo")
    {
        var url =
            $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(ticker)}?interval={interval}&range={range}&includePrePost=false";
        using var resp = await http.GetAsync(url, cancellationToken);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)resp.StatusCode}: {body[..Math.Min(180, body.Length)]}");

        using var doc = JsonDocument.Parse(body);
        var result = doc.RootElement.GetProperty("chart").GetProperty("result");
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
            return [];

        var r0 = result[0];
        if (!r0.TryGetProperty("timestamp", out var tsEl) || tsEl.ValueKind != JsonValueKind.Array)
            return [];

        var quote = r0.GetProperty("indicators").GetProperty("quote")[0];
        var opens = quote.GetProperty("open");
        var highs = quote.GetProperty("high");
        var lows = quote.GetProperty("low");
        var closes = quote.GetProperty("close");
        var volumes = quote.GetProperty("volume");

        var list = new List<GetHistoricalData>();
        for (int i = 0; i < tsEl.GetArrayLength(); i++)
        {
            if (closes[i].ValueKind == JsonValueKind.Null || highs[i].ValueKind == JsonValueKind.Null ||
                lows[i].ValueKind == JsonValueKind.Null)
                continue;
            if (opens[i].ValueKind == JsonValueKind.Null)
                continue;

            var dt = DateTimeOffset.FromUnixTimeSeconds(tsEl[i].GetInt64()).LocalDateTime;
            if (dt < startDate) continue;

            list.Add(new GetHistoricalData
            {
                Date = dt,
                Open = opens[i].GetDouble(),
                Close = closes[i].GetDouble(),
                High = highs[i].GetDouble(),
                Low = lows[i].GetDouble(),
                Volume = volumes[i].ValueKind == JsonValueKind.Null ? 0 : volumes[i].GetInt64()
            });
        }

        return list.OrderBy(x => x.Date).ToList();
    }
}
