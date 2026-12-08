using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using WebApplication1.Services;
using Microsoft.Data.Sqlite;
using System.Data;
using Dapper;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient();
builder.Services.AddSingleton<NseDataSyncService>();
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddScoped<TokenService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NseDataSyncService>());
// 1. Register SQLite IDbConnection for Dapper
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=screener.db";
builder.Services.AddScoped<IDbConnection>(_ => new SqliteConnection(connectionString));
// 1. Configure CORS for both local dev and your GitHub Pages site
builder.Services.AddCors(options =>
{
    options.AddPolicy("ReactPolicy", policy =>
    {
        policy.WithOrigins(
                  "https://pbaskarse.github.io",
                 "http://localhost:5173",
                "http://localhost:3000"
              )
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials(); // Required for cookies
    });
});

// 2. Configure JWT Authentication to read from Cookies
var jwtSecret = builder.Configuration["Jwt:Key"] ?? "YourSuperSecretKeyThatIsAtLeast32CharsLong!";

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret))
        };

        // Extract JWT from the "auth_token" cookie instead of the Authorization header
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                context.Token = context.Request.Cookies["auth_token"];
                return Task.CompletedTask;
            }
        };
    });


var app = builder.Build();

// 3. Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseHttpsRedirection();
}
app.UseRouting();
app.UseCors("ReactPolicy");
app.UseAuthentication(); // Must precede UseAuthorization
app.UseAuthorization();
app.MapControllers();


// 4. Auto-create the Items table in SQLite on startup
// 4. Initialize SQLite Database, WAL Mode, and Seed Indian Stocks
using (var connection = new SqliteConnection(connectionString))
{
    connection.Open();
    connection.Execute("PRAGMA journal_mode=WAL;");

    connection.Execute("""
        CREATE TABLE IF NOT EXISTS Stocks (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Symbol TEXT NOT NULL UNIQUE,
            CompanyName TEXT NOT NULL,
            Sector TEXT NOT NULL,
            CurrentPrice REAL NOT NULL,
            MarketCap REAL NOT NULL,
            StockPE REAL NOT NULL,
            ROE REAL NOT NULL,
            ROCE REAL NOT NULL,
            DebtToEquity REAL NOT NULL,
            DividendYield REAL NOT NULL,
            UpdatedAt TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS WatchlistItems (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            UserId TEXT NOT NULL,
            Symbol TEXT NOT NULL,
            AddedAt TEXT NOT NULL,
            UNIQUE(UserId, Symbol)
        );
        """);

    var stockCount = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Stocks;");
    if (stockCount == 0)
    {
        connection.Execute("""
            INSERT INTO Stocks (Symbol, CompanyName, Sector, CurrentPrice, MarketCap, StockPE, ROE, ROCE, DebtToEquity, DividendYield, UpdatedAt)
            VALUES 
            ('RELIANCE', 'Reliance Industries Ltd', 'Energy', 1285.50, 1739000, 24.8, 9.2, 10.4, 0.41, 0.39, datetime('now')),
            ('TCS', 'Tata Consultancy Services Ltd', 'IT', 4120.00, 1490000, 30.1, 51.5, 64.2, 0.08, 1.35, datetime('now')),
            ('HDFCBANK', 'HDFC Bank Ltd', 'Banking', 1740.25, 1325000, 19.4, 16.8, 7.9, 0.00, 1.12, datetime('now')),
            ('BHARTIARTL', 'Bharti Airtel Ltd', 'Telecom', 1645.00, 938000, 54.2, 14.1, 13.5, 1.85, 0.48, datetime('now')),
            ('ICICIBANK', 'ICICI Bank Ltd', 'Banking', 1295.80, 912000, 18.9, 17.9, 8.2, 0.00, 0.77, datetime('now')),
            ('INFY', 'Infosys Ltd', 'IT', 1890.00, 785000, 28.5, 31.8, 40.1, 0.10, 2.05, datetime('now')),
            ('ITC', 'ITC Ltd', 'FMCG', 478.60, 598000, 28.9, 28.4, 36.7, 0.00, 2.87, datetime('now')),
            ('SUNPHARMA', 'Sun Pharmaceutical Industries', 'Pharma', 1810.00, 434000, 38.2, 16.5, 19.8, 0.04, 0.85, datetime('now')),
            ('TATAMOTORS', 'Tata Motors Ltd', 'Automobile', 795.40, 292000, 9.8, 34.1, 21.6, 0.72, 0.75, datetime('now')),
            ('COALINDIA', 'Coal India Ltd', 'Mining', 415.20, 255000, 7.2, 46.5, 61.2, 0.06, 6.14, datetime('now'));
            """);
    }
}

app.MapGet("/", () => Results.Ok(new { status = "IndiaScreener API is running" }));

app.Run();
