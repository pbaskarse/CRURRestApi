using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace WebApplication1.Services
{
    public class NseDataSyncService(
        IConfiguration _configuration,
        IHttpClientFactory _httpClientFactory,
        ILogger<NseDataSyncService> _logger) : BackgroundService
    {
        private string ConnectionString =>
            _configuration.GetConnectionString("DefaultConnection") ?? "Data Source=screener.db";

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Wait 5 seconds after startup so web requests initialize cleanly first
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SyncAllMarketDataAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during scheduled NSE market data sync.");
                }

                // Re-run once every 12 hours
                await Task.Delay(TimeSpan.FromHours(12), stoppingToken);
            }
        }

        public async Task SyncAllMarketDataAsync(CancellationToken ct = default)
        {
            _logger.LogInformation("Starting NSE stock list and price sync...");

            await using var db = new SqliteConnection(ConnectionString);
            await db.OpenAsync(ct);

            await SyncNseEquityListAsync(db, ct);
            await SyncLatestBhavcopyPricesAsync(db, ct);
            await EnrichTopFundamentalsAsync(db, batchLimit: 50, ct);

            _logger.LogInformation("NSE market data sync completed.");
        }

        // 1. Download official NSE EQUITY_L.csv (~2,000+ stocks)
        private async Task SyncNseEquityListAsync(SqliteConnection db, CancellationToken ct)
        {
            var client = CreateNseHttpClient();
            var response = await client.GetAsync("https://nsearchives.nseindia.com/content/equities/EQUITY_L.csv", ct);
            response.EnsureSuccessStatusCode();

            // Guard against NSE returning an HTML block page with a 200 OK status
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType != null && contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                var preview = await response.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException($"NSE returned HTML instead of CSV. Preview: {preview[..Math.Min(200, preview.Length)]}");
            }

            await using var csvStream = await response.Content.ReadAsStreamAsync(ct);


            using var parser = new TextFieldParser(csvStream);
            parser.TextFieldType = FieldType.Delimited;
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;

            if (!parser.EndOfData) parser.ReadLine(); // Skip header

            using var transaction = db.BeginTransaction();
            int count = 0;

            while (!parser.EndOfData && !ct.IsCancellationRequested)
            {
                var fields = parser.ReadFields();
                if (fields == null || fields.Length < 3) continue;

                var symbol = fields[0].Trim();
                var companyName = fields[1].Trim();
                var series = fields[2].Trim();

                if (series != "EQ") continue;

                await db.ExecuteAsync("""
                    INSERT OR IGNORE INTO Stocks 
                    (Symbol, CompanyName, Sector, CurrentPrice, MarketCap, StockPE, ROE, ROCE, DebtToEquity, DividendYield, UpdatedAt)
                    VALUES 
                    (@Symbol, @CompanyName, 'General', 0, 0, 0, 0, 0, 0, 0, datetime('now'));
                    """, new { Symbol = symbol, CompanyName = companyName }, transaction);

                count++;
            }

            transaction.Commit();
            _logger.LogInformation("Synced {Count} NSE EQ symbols.", count);
        }

        // 2. Download latest NSE Bhavcopy CSV for EOD closing prices
        private async Task SyncLatestBhavcopyPricesAsync(SqliteConnection db, CancellationToken ct)
        {
            var client = CreateNseHttpClient();
            var istZone = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
            var istNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, istZone);

            // Check today and up to 5 previous days to handle weekends/market holidays
            for (int daysBack = 0; daysBack <= 5; daysBack++)
            {
                var targetDate = istNow.AddDays(-daysBack);
                if (targetDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;

                var dateStr = targetDate.ToString("ddMMyyyy", CultureInfo.InvariantCulture);
               var url = $"https://nseindia.com_{dateStr}.csv";

                try
                {
                    var response = await client.GetAsync(url, ct);
                    if (!response.IsSuccessStatusCode) continue;

                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var parser = new TextFieldParser(stream);
                    parser.TextFieldType = FieldType.Delimited;
                    parser.SetDelimiters(",");
                    parser.HasFieldsEnclosedInQuotes = true;

                    if (!parser.EndOfData) parser.ReadLine(); // Skip header

                    using var transaction = db.BeginTransaction();
                    int updated = 0;

                    while (!parser.EndOfData && !ct.IsCancellationRequested)
                    {
                        var cols = parser.ReadFields();
                        // Columns: SYMBOL(0), SERIES(1), DATE1(2), PREV_CLOSE(3), OPEN(4), HIGH(5), LOW(6), LAST(7), CLOSE(8)
                        if (cols == null || cols.Length < 9) continue;

                        var symbol = cols[0].Trim();
                        var series = cols[1].Trim();
                        if (series != "EQ") continue;

                        if (decimal.TryParse(cols[8].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var closePrice))
                        {
                            await db.ExecuteAsync("""
                                UPDATE Stocks 
                                SET CurrentPrice = @Price, UpdatedAt = datetime('now')
                                WHERE Symbol = @Symbol;
                                """, new { Price = closePrice, Symbol = symbol }, transaction);
                            updated++;
                        }
                    }

                    transaction.Commit();
                    _logger.LogInformation("Updated EOD prices for {Count} stocks from Bhavcopy ({Date}).", updated, dateStr);
                    return; // Stop once latest trading day is processed
                }
                catch (HttpRequestException)
                {
                    // File not yet published for this date; try previous day
                }
            }
        }

        // 3. Enrich fundamental ratios (Sector, Market Cap, P/E, ROE, Debt/Eq) in throttled batches
        private async Task EnrichTopFundamentalsAsync(SqliteConnection db, int batchLimit, CancellationToken ct)
        {
            var symbols = (await db.QueryAsync<string>("""
                SELECT Symbol FROM Stocks 
                WHERE MarketCap = 0 AND CurrentPrice > 0
                ORDER BY CurrentPrice DESC
                LIMIT @Limit;
                """, new { Limit = batchLimit })).ToList();

            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");

            foreach (var symbol in symbols)
            {
                if (ct.IsCancellationRequested) break;

                try
                {
                    var url = $"https://yahoo.com{symbol}.NS?modules=assetProfile,summaryDetail,financialData,defaultKeyStatistics";
                    var json = await client.GetStringAsync(url, ct);
                    using var doc = JsonDocument.Parse(json);

                    var result = doc.RootElement
                        .GetProperty("quoteSummary")
                        .GetProperty("result")[0];

                    var sector = result.TryGetProperty("assetProfile", out var profile) &&
                                 profile.TryGetProperty("sector", out var secProp)
                        ? secProp.GetString() ?? "General"
                        : "General";

                    decimal marketCapCr = 0;
                    decimal trailingPE = 0;
                    decimal divYield = 0;

                    if (result.TryGetProperty("summaryDetail", out var summary))
                    {
                        if (summary.TryGetProperty("marketCap", out var mc) && mc.TryGetProperty("raw", out var mcRaw))
                            marketCapCr = Math.Round(mcRaw.GetDecimal() / 10_000_000m, 2); // Convert INR to Crores

                        if (summary.TryGetProperty("trailingPE", out var pe) && pe.TryGetProperty("raw", out var peRaw))
                            trailingPE = Math.Round(peRaw.GetDecimal(), 2);

                        if (summary.TryGetProperty("dividendYield", out var dy) && dy.TryGetProperty("raw", out var dyRaw))
                            divYield = Math.Round(dyRaw.GetDecimal() * 100m, 2);
                    }

                    decimal roe = 0;
                    decimal debtToEquity = 0;

                    if (result.TryGetProperty("financialData", out var fin))
                    {
                        if (fin.TryGetProperty("returnOnEquity", out var roeProp) && roeProp.TryGetProperty("raw", out var roeRaw))
                            roe = Math.Round(roeRaw.GetDecimal() * 100m, 2);

                        if (fin.TryGetProperty("debtToEquity", out var dteProp) && dteProp.TryGetProperty("raw", out var dteRaw))
                            debtToEquity = Math.Round(dteRaw.GetDecimal() / 100m, 2);
                    }

                    await db.ExecuteAsync("""
                        UPDATE Stocks 
                        SET Sector = @Sector,
MarketCap = @MarketCap,
StockPE = @StockPE,
ROE = @ROE,
ROCE = @ROE,
DebtToEquity = @DebtToEquity,
DividendYield = @DividendYield,
UpdatedAt = datetime('now')
WHERE Symbol = @Symbol;
""", new
                    {
                        Sector = sector,
                        MarketCap = marketCapCr,
                        StockPE = trailingPE,
                        ROE = roe,
                        DebtToEquity = debtToEquity,
                        DividendYield = divYield,
                        Symbol = symbol
                    });
                    // Throttle requests to avoid rate limiting
                    await Task.Delay(300, ct);
                }
                catch
                {
                    // Skip symbols without Yahoo summary data
                }
            }
        }
        private HttpClient CreateNseHttpClient()
        {
            var client = _httpClientFactory.CreateClient("NseClient");
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Add("Accept", "text/csv,application/csv,text/plain,*/*");
            client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
            client.DefaultRequestHeaders.Add("Referer", "https://nseindia.com");
            return client;
        }
    }
}