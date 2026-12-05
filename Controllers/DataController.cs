using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;


namespace WebApplication1.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class DataController : ControllerBase
{
    [HttpGet("secret")]
    public IActionResult GetSecretData()
    {
        var user = User.Identity?.Name;
        return Ok(new { Message = $"Hello {user}, you accessed a protected endpoint!" });
    }

    [HttpGet("admin-only")]
    [Authorize(Roles = "Admin")]
    public IActionResult GetAdminData()
    {
        return Ok(new { Message = "Welcome, Admin." });
    }
}
