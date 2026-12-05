using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Dapper;
using Microsoft.Data.Sqlite;
using WebApplication1.Models;
using System.Data;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ItemsController(IConfiguration configuration) : ControllerBase
    {
        private readonly string _connectionString = configuration.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

        private IDbConnection CreateConnection() => new SqliteConnection(_connectionString);

        private static readonly List<string> Items = new() { "Laptop", "Keyboard" };

        [HttpGet]
        //public ActionResult<IEnumerable<string>> GetAll() => Ok(Items);
        public async Task<ActionResult<IEnumerable<Item>>> GetAll()
        {
            using var connection = CreateConnection();
            var items = await connection.QueryAsync<Item>("SELECT * FROM Items");
            return Ok(items);
        }

        [HttpGet("{id}")]
        // public ActionResult<string> GetById(int id)
        // {
        //     if (id < 0 || id >= Items.Count) return NotFound();
        //     return Ok(Items[id]);
        // }
        public async Task<ActionResult<Item>> GetById(int id)
        {
            using var connection = CreateConnection();
            var item = await connection.QueryFirstOrDefaultAsync<Item>("SELECT * FROM Items WHERE Id = @Id", new { Id = id });
            if (item == null) return NotFound();
            return Ok(item);
        }

        [HttpPost]
        // public ActionResult Create([FromBody] string item)
        // {
        //     Items.Add(item);
        //     return CreatedAtAction(nameof(GetById), new { id = Items.Count - 1 }, item);
        // }
        public async Task<ActionResult<Item>> Create([FromBody] Item item)
        {
            using var connection = CreateConnection();
           var sql = "INSERT INTO Items (Name, Price) VALUES (@Name, @Price); SELECT last_insert_rowid();";
            var id = await connection.QuerySingleAsync<int>(sql, item);
            item.Id = id;
            return CreatedAtAction(nameof(GetById), new { id = item.Id }, item);
        }
        [HttpGet("getorders")]
        [Authorize] // Rejects requests without a valid Bearer token
        public IActionResult GetOrders()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return Ok(new { Message = $"Authenticated user: {userId}" });
        }
    }
}
