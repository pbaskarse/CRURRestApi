using System.Data;
using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WebApplication1.Services;

namespace WebApplication1.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class ScreenerController(
    IDbConnection db,
    ILogger<ScreenerController> logger) : ControllerBase
{
    public sealed record FilterRule(string Field, string Operator, decimal Value);

    public sealed record ScreenerQueryRequest(
        List<FilterRule>? Filters = null,
        string? Sector = null,
        string? Search = null,
        string? SortBy = "MarketCap",
        bool Descending = true,
        int Page = 1,
        int PageSize = 25);

    public sealed class StockDto
    {
        public int Id { get; set; }
        public string Symbol { get; set; } = "";
        public string CompanyName { get; set; } = "";
        public string Sector { get; set; } = "";
        public decimal CurrentPrice { get; set; }
        public decimal MarketCap { get; set; }
        public decimal StockPE { get; set; }
        public decimal ROE { get; set; }
        public decimal ROCE { get; set; }
        public decimal DebtToEquity { get; set; }
        public decimal DividendYield { get; set; }
    }

    private static readonly Dictionary<string, string> AllowedColumns =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["marketcap"] = "MarketCap",
            ["stockpe"] = "StockPE",
            ["roe"] = "ROE",
            ["roce"] = "ROCE",
            ["debttoequity"] = "DebtToEquity",
            ["dividendyield"] = "DividendYield",
            ["currentprice"] = "CurrentPrice",
            ["symbol"] = "Symbol",
            ["companyname"] = "CompanyName"
        };

    private static readonly HashSet<string> AllowedOperators =
        new(StringComparer.Ordinal) { ">", "<", ">=", "<=", "=" };

    [HttpPost("query")]
    [AllowAnonymous]
    public async Task<IActionResult> RunQuery(
        [FromBody] ScreenerQueryRequest request,
        CancellationToken cancellationToken)
    {
        var where = new System.Text.StringBuilder(" WHERE 1=1");
        var parameters = new DynamicParameters();
        var index = 0;

        if (!string.IsNullOrWhiteSpace(request.Sector) &&
            !request.Sector.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            where.Append(" AND Sector = @Sector");
            parameters.Add("Sector", request.Sector.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            where.Append(" AND (Symbol LIKE @Search OR CompanyName LIKE @Search)");
            parameters.Add("Search", $"%{request.Search.Trim()}%");
        }

        foreach (var rule in request.Filters ?? [])
        {
            if (rule is null ||
                !AllowedColumns.TryGetValue(rule.Field ?? "", out var column) ||
                !AllowedOperators.Contains(rule.Operator ?? ""))
                continue;

            var parameterName = $"value{index++}";
            where.Append($" AND {column} {rule.Operator} @{parameterName}");
            parameters.Add(parameterName, rule.Value);
        }

        var page = Math.Max(1, request.Page);
        var pageSize = Math.Clamp(request.PageSize, 10, 100);
        var offset = (page - 1) * pageSize;

        var sortColumn = AllowedColumns.TryGetValue(request.SortBy ?? "", out var safeColumn)
            ? safeColumn
            : "MarketCap";
        var direction = request.Descending ? "DESC" : "ASC";

        var countSql = $"SELECT COUNT(*) FROM Stocks{where};";
        var dataSql = $"""
            SELECT Id, Symbol, CompanyName, Sector, CurrentPrice, MarketCap,
                   StockPE, ROE, ROCE, DebtToEquity, DividendYield
            FROM Stocks
            {where}
            ORDER BY {sortColumn} {direction}, Symbol ASC
            LIMIT @Limit OFFSET @Offset;
            """;

        parameters.Add("Limit", pageSize);
        parameters.Add("Offset", offset);

        var totalCount = await db.ExecuteScalarAsync<int>(
            new CommandDefinition(countSql, parameters,
                cancellationToken: cancellationToken));

        var items = await db.QueryAsync<StockDto>(
            new CommandDefinition(dataSql, parameters,
                cancellationToken: cancellationToken));

        return Ok(new
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    [HttpPost("sync")]
    [AllowAnonymous]
    public IActionResult TriggerSync(
        [FromServices] NseDataSyncService syncService)
    {
        // SyncAllMarketDataAsync prevents overlapping runs internally.
        _ = Task.Run(async () =>
        {
            try
            {
                await syncService.SyncAllMarketDataAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Manual NSE synchronization failed.");
            }
        });


        return Accepted(new
        {
            message = "NSE synchronization requested. Check backend logs for progress."
        });
    }

    [HttpGet("watchlist")]
    [Authorize]
    public async Task<IActionResult> GetWatchlist(CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        var stocks = await db.QueryAsync<StockDto>(
            new CommandDefinition("""
                SELECT s.Id, s.Symbol, s.CompanyName, s.Sector, s.CurrentPrice,
                       s.MarketCap, s.StockPE, s.ROE, s.ROCE,
                       s.DebtToEquity, s.DividendYield
                FROM Stocks s
                INNER JOIN WatchlistItems w ON s.Symbol = w.Symbol
                WHERE w.UserId = @UserId
                ORDER BY w.AddedAt DESC;
                """,
                new { UserId = userId },
                cancellationToken: cancellationToken));

        return Ok(stocks);
    }

    [HttpPost("watchlist/{symbol}")]
    [Authorize]
    public async Task<IActionResult> AddToWatchlist(
        string symbol,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        symbol = symbol.Trim().ToUpperInvariant();

        var exists = await db.ExecuteScalarAsync<int>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Stocks WHERE Symbol = @Symbol;",
                new { Symbol = symbol },
                cancellationToken: cancellationToken));

        if (exists == 0)
            return NotFound(new { message = "Stock symbol was not found." });

        await db.ExecuteAsync(new CommandDefinition("""
            INSERT OR IGNORE INTO WatchlistItems (UserId, Symbol, AddedAt)
            VALUES (@UserId, @Symbol, datetime('now'));
            """,
            new { UserId = userId, Symbol = symbol },
            cancellationToken: cancellationToken));

        return Ok(new { message = $"{symbol} added to watchlist." });
    }

    [HttpDelete("watchlist/{symbol}")]
    [Authorize]
    public async Task<IActionResult> RemoveFromWatchlist(
        string symbol,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        await db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM WatchlistItems
            WHERE UserId = @UserId AND Symbol = @Symbol;
            """,
            new

            {
                UserId = userId,
                Symbol = symbol.Trim().ToUpperInvariant()
            },
            cancellationToken: cancellationToken));

        return Ok(new { message = $"{symbol.ToUpperInvariant()} removed." });
    }
}
