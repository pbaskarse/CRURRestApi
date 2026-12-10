using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using WebApplication1.Services;
using Microsoft.Data.Sqlite;
using System.Data;
using Dapper;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient("NseClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(25);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
        "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.Accept.ParseAdd(
        "text/html,application/xhtml+xml,application/xml;q=0.9,application/json,*/*;q=0.8");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
    client.DefaultRequestHeaders.ConnectionClose = false;
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    UseCookies = true,
    CookieContainer = new System.Net.CookieContainer(),
    AutomaticDecompression = System.Net.DecompressionMethods.All,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10)
});

builder.Services.AddSingleton<NseDataSyncService>();

builder.Services.AddHostedService<NseDataSyncService>(sp =>
    sp.GetRequiredService<NseDataSyncService>());
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddScoped<TokenService>();
var connectionString =
    builder.Configuration.GetConnectionString("DefaultConnection")
    ?? $"Data Source={Path.Combine(
        builder.Environment.ContentRootPath,
        "screener.db")}";

builder.Configuration["ConnectionStrings:DefaultConnection"]
    = connectionString;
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

// 2. Add Request Timeouts
builder.Services.AddRequestTimeouts(options =>
{
    options.AddPolicy("FastAuthPolicy", TimeSpan.FromSeconds(3));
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
app.UseRequestTimeouts();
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

   var stockCount = await connection.ExecuteScalarAsync<int>(
    "SELECT COUNT(*) FROM Stocks;");

app.Logger.LogInformation(
    "SQLite initialized. Existing stock count: {StockCount}",
    stockCount);
}

app.MapGet("/", () => Results.Ok(new { status = "IndiaScreener API is running" }));

app.Run();
