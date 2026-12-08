using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Data;
using System.Security.Claims;
using System.Text;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class ScreenerController(IDbConnection _db) : ControllerBase
    {
        public record FilterRule(string Field, string Operator, decimal Value);
        public record ScreenerQueryRequest(
            List<FilterRule> Filters,
            string? Sector = null,
            string? SortBy = "MarketCap",
            bool Descending = true
        );

        public class StockDto
        {
            public int Id { get; set; }
            public string Symbol { get; set; } = string.Empty;
            public string CompanyName { get; set; } = string.Empty;
            public string Sector { get; set; } = string.Empty;
            public decimal CurrentPrice { get; set; }
            public decimal MarketCap { get; set; }
            public decimal StockPE { get; set; }
            public decimal ROE { get; set; }
            public decimal ROCE { get; set; }
            public decimal DebtToEquity { get; set; }
            public decimal DividendYield { get; set; }
        }

        private static readonly Dictionary<string, string> AllowedColumns = new(StringComparer.OrdinalIgnoreCase)
        {
            ["marketcap"] = "MarketCap",
            ["stockpe"] = "StockPE",
            ["roe"] = "ROE",
            ["roce"] = "ROCE",
            ["debttoequity"] = "DebtToEquity",
            ["dividendyield"] = "DividendYield",
            ["currentprice"] = "CurrentPrice"
        };

        private static readonly HashSet<string> AllowedOperators = [">", "<", ">=", "<=", "="];

        [HttpPost("query")]
        public async Task<IActionResult> RunQuery([FromBody] ScreenerQueryRequest request)
        {
            var sql = new StringBuilder("SELECT * FROM Stocks WHERE 1=1");
            var parameters = new DynamicParameters();
            int index = 0;

            if (!string.IsNullOrWhiteSpace(request.Sector) && request.Sector != "ALL")
            {
                sql.Append(" AND Sector = @Sector");
                parameters.Add("@Sector", request.Sector);
            }

            foreach (var rule in request.Filters)
            {
                if (AllowedColumns.TryGetValue(rule.Field, out var safeColumn) &&
                    AllowedOperators.Contains(rule.Operator))
                {
                    var paramName = $"@val{index++}";
                    sql.Append($" AND {safeColumn} {rule.Operator} {paramName}");
                    parameters.Add(paramName, rule.Value);
                }
            }

            var sortColumn = AllowedColumns.TryGetValue(request.SortBy ?? "", out var safeSort)
                ? safeSort
                : "MarketCap";
            var direction = request.Descending ? "DESC" : "ASC";

            sql.Append($" ORDER BY {sortColumn} {direction} LIMIT 100;");

            var stocks = await _db.QueryAsync<StockDto>(sql.ToString(), parameters);
            return Ok(stocks);
        }

        [HttpGet("watchlist")]
        public async Task<IActionResult> GetWatchlist()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var stocks = await _db.QueryAsync<StockDto>("""
                SELECT s.* FROM Stocks s
                INNER JOIN WatchlistItems w ON s.Symbol = w.Symbol
                WHERE w.UserId = @UserId
                ORDER BY w.AddedAt DESC;
                """, new { UserId = userId });

            return Ok(stocks);
        }

        [HttpPost("watchlist/{symbol}")]
        public async Task<IActionResult> AddToWatchlist(string symbol)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            await _db.ExecuteAsync("""
                INSERT OR IGNORE INTO WatchlistItems (UserId, Symbol, AddedAt)
                VALUES (@UserId, @Symbol, datetime('now'));
                """, new { UserId = userId, Symbol = symbol.ToUpperInvariant() });

            return Ok(new { message = $"{symbol.ToUpperInvariant()} added." });
        }

        [HttpDelete("watchlist/{symbol}")]
        public async Task<IActionResult> RemoveFromWatchlist(string symbol)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            await _db.ExecuteAsync("""
                DELETE FROM WatchlistItems 
                WHERE UserId = @UserId AND Symbol = @Symbol;
                """, new { UserId = userId, Symbol = symbol.ToUpperInvariant() });

            return Ok(new { message = $"{symbol.ToUpperInvariant()} removed." });
        }
    }
}
