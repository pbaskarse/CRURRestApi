using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace WebApplication1.Services;

public sealed class NseDataSyncService(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    ILogger<NseDataSyncService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private string ConnectionString =>
        configuration.GetConnectionString("DefaultConnection")
        ?? "Data Source=screener.db";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the web host time to finish starting.
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAllMarketDataAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scheduled NSE synchronization failed.");
            }

            try
            {
                // NSE EOD/quote data does not need to be polled continuously.
                await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task SyncAllMarketDataAsync(CancellationToken ct = default)
    {
        // Prevent the scheduled sync and the manual API trigger from overlapping.
        if (!await _syncLock.WaitAsync(0, ct))
        {
            logger.LogInformation("A stock synchronization is already running.");
            return;
        }

        try
        {
            logger.LogInformation("Starting NSE stock synchronization.");

            await using var db = new SqliteConnection(ConnectionString);
            await db.OpenAsync(ct);

            await SyncNseEquityListAsync(db, ct);
            await SyncNseQuotesAsync(db, batchLimit: 50, ct);

            logger.LogInformation("NSE stock synchronization finished.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task SyncNseEquityListAsync(
        SqliteConnection db,
        CancellationToken ct)
    {
        
        var client = httpClientFactory.CreateClient("NseClient");
        var url = "https://nsearchives.nseindia.com/content/equities/EQUITY_L.csv";

        using var response = await client.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "NSE equity CSV request returned HTTP {StatusCode}.",
                (int)response.StatusCode);
            response.EnsureSuccessStatusCode();
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true)
        {
            var bodyPreview = (await response.Content.ReadAsStringAsync(ct))
                .ReplaceLineEndings(" ");
            bodyPreview = bodyPreview[..Math.Min(bodyPreview.Length, 200)];
            throw new InvalidOperationException(
                $"NSE returned HTML ({mediaType}) instead of EQUITY_L.csv. Preview: {bodyPreview}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var parser = new TextFieldParser(stream);
        parser.TextFieldType = FieldType.Delimited;
        parser.SetDelimiters(",");
        parser.HasFieldsEnclosedInQuotes = true;

        if (!parser.EndOfData)
            parser.ReadFields(); // Header row.

        using var transaction = db.BeginTransaction();
        var insertedOrExisting = 0;

        while (!parser.EndOfData && !ct.IsCancellationRequested)
        {
            var fields = parser.ReadFields();
            if (fields is null || fields.Length < 3)
                continue;

            var symbol = fields[0].Trim();
            var companyName = fields[1].Trim();
            var series = fields[2].Trim();

            if (string.IsNullOrWhiteSpace(symbol) ||
                string.IsNullOrWhiteSpace(companyName) ||
                !series.Equals("EQ", StringComparison.OrdinalIgnoreCase))
                continue;

            await db.ExecuteAsync("""
                INSERT OR IGNORE INTO Stocks
                    (Symbol, CompanyName, Sector, CurrentPrice, MarketCap,
                     StockPE, ROE, ROCE, DebtToEquity, DividendYield, UpdatedAt)
                VALUES
                    (@Symbol, @CompanyName, 'General', 0, 0, 0, 0, 0, 0, 0,
                     datetime('now'));
                """,
                new { Symbol = symbol, CompanyName = companyName },
                transaction);

            // Also refresh the company name when NSE changes its listing name.
            await db.ExecuteAsync("""
                UPDATE Stocks
                SET CompanyName = @CompanyName
                WHERE Symbol = @Symbol;
                """,
                new { Symbol = symbol, CompanyName = companyName },
                transaction);

            insertedOrExisting++;
        }

        transaction.Commit();
        logger.LogInformation("Processed {Count} NSE equity symbols.", insertedOrExisting);
    }

    private async Task SyncNseQuotesAsync(
        SqliteConnection db,
        int batchLimit,
        CancellationToken ct)
    {
        
        var client = httpClientFactory.CreateClient("NseClient");

        // NSE commonly requires a first request to its home page to establish cookies.
        using (var homeResponse = await client.GetAsync("https://www.nseindia.com/", ct))
        {
            if (!homeResponse.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "NSE home-page cookie initialization returned HTTP {StatusCode}.",
                    (int)homeResponse.StatusCode);
            }
        }


        var symbols = (await db.QueryAsync<string>(
            new CommandDefinition("""
                SELECT Symbol
                FROM Stocks
                ORDER BY
                    CASE WHEN CurrentPrice <= 0 THEN 0 ELSE 1 END,
                    UpdatedAt ASC,
                    Symbol ASC
                LIMIT @Limit;
                """,
                new { Limit = batchLimit },
                cancellationToken: ct))).ToList();

        var updated = 0;

        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var url = "https://www.nseindia.com/api/quote-equity?symbol=" +
                          Uri.EscapeDataString(symbol);


                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Referrer = new Uri("https://www.nseindia.com/");
                request.Headers.Accept.ParseAdd("application/json, text/plain, */*");

                // using var response = await client.SendAsync(request, ct);
                // if (!response.IsSuccessStatusCode)
                // {
                //     logger.LogWarning(
                //         "NSE quote request for {Symbol} returned HTTP {StatusCode}.",
                //         symbol, (int)response.StatusCode);
                //     continue;
                // }
                 using var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning(
                        "NSE quote request for {Symbol} returned HTTP {StatusCode}.",
                        symbol, (int)response.StatusCode);

                    if ((int)response.StatusCode is 401 or 403 or 429)
                    {
                        logger.LogWarning(
                            "Stopping quote batch early due to NSE rate-limit/blocking status {StatusCode}.",
                            (int)response.StatusCode);
                        break;
                    }

                    continue;
                }

                await using var contentStream =
                    await response.Content.ReadAsStreamAsync(ct);

                using var document = await JsonDocument.ParseAsync(
                    contentStream, cancellationToken: ct);

                var root = document.RootElement;

                if (!TryGetNestedDecimal(root, out var lastPrice,
                        "priceInfo", "lastPrice") ||
                    lastPrice <= 0)
                {
                    logger.LogWarning(
                        "NSE response did not contain a valid lastPrice for {Symbol}.",
                        symbol);
                    continue;
                }

                var sector = TryGetNestedString(root,
                    "industryInfo", "sector") ?? "General";

                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE Stocks
                    SET CurrentPrice = @CurrentPrice,
                        Sector = CASE
                            WHEN @Sector IS NULL OR @Sector = '' OR @Sector = 'General'
                            THEN Sector ELSE @Sector END,
                        UpdatedAt = datetime('now')
                    WHERE Symbol = @Symbol;
                    """,
                    new
                    {
                        Symbol = symbol,
                        CurrentPrice = lastPrice,
                        Sector = sector
                    },
                    cancellationToken: ct));

                updated++;

                // Be polite to NSE; aggressive parallel requests may be blocked.
                await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "NSE returned invalid JSON for {Symbol}.", symbol);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "NSE quote request failed for {Symbol}.", symbol);
            }
        }

        logger.LogInformation(
            "NSE quote batch completed. Updated {Updated} of {Attempted} symbols.",
            updated, symbols.Count);
    }

    private static bool TryGetNestedDecimal(
        JsonElement element,
        out decimal value,
        params string[] path)
    {
        value = 0;
        foreach (var propertyName in path)
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty(propertyName, out element))
                return false;
        }

        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetDecimal(out value);

        if (element.ValueKind == JsonValueKind.String)
            return decimal.TryParse(
                element.GetString(),
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out value);

        return false;
    }

    private static string? TryGetNestedString(
        JsonElement element,
        params string[] path)
    {
        foreach (var propertyName in path)
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty(propertyName, out element))
                return null;
        }

        return element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
    }
}
