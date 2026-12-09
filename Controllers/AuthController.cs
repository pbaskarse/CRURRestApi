using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Timeouts; // 1. Added for [RequestTimeout]

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController(IConfiguration _configuration) : ControllerBase
    {
public record LoginRequest(string Username, string Password);
        [HttpPost("login")]
        [RequestTimeout("FastAuthPolicy")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Server: Login started...");

            try
            {
                // Simulates a 5-second database query
                await Task.Delay(5000, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Server: Canceled! (React aborted or 3s timeout hit)");
                throw;
            }
            if (request.Username == "admin" && request.Password == "Password123!")
            {
                var userId = "101";
                var userName = "Baskar";
                var userRole = "Software Developer";
                var token = GenerateJwtToken(userId, userName, userRole);
                var cookieoptions = new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.None,
                    Expires = DateTime.UtcNow.AddHours(1)
                };
                Response.Cookies.Append("auth_token", token, cookieoptions);
                return Ok(new { Token = token });
            }

              return Unauthorized(new { message = "Invalid credentials" });
        }

        [Authorize] // <-- Add this attribute
        [HttpGet("profile")]
        public async Task<IActionResult> GetProfile(CancellationToken cancellationToken)
        {
            // 3. Read the data back on subsequent requests
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var name = User.FindFirstValue(ClaimTypes.Name);
            var role = User.FindFirstValue(ClaimTypes.Role);

            if (string.IsNullOrEmpty(userId))
            {
                return Unauthorized(new { message = "Session expired or not logged in" });
            }

            // Example: If you fetch additional profile data from a database, pass the token
            // var profileDetails = await _userService.GetDetailsAsync(userId, cancellationToken);
            await Task.CompletedTask;
            return Ok(new
            {
                Id = userId,
                Name = name,
                Role = role
            });
        }

        [HttpPost("logout")]
        public IActionResult Logout()
        {
            Response.Cookies.Delete("auth_token", new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.None
            });
            return Ok(new { message = "Cookies Cleared,Logged Out" });
        }
        private string GenerateJwtToken(string userId, string userName, string userRole)
        {
            var jwtKey = _configuration["Jwt:Key"] ?? throw new InvalidOperationException("JWT Key is missing.");
            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

            // Map your variables to standard JWT claims
            var claims = new[]
            {
        new Claim(JwtRegisteredClaimNames.Sub, userId),       // Subject (User ID)
        new Claim(ClaimTypes.NameIdentifier, userId),         // Standard ASP.NET User ID
        new Claim(ClaimTypes.Name, userName),                 // Username ("Baskar")
        new Claim(ClaimTypes.Role, userRole),                 // Role ("User")
        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
    };

            var token = new JwtSecurityToken(
                issuer: _configuration["Jwt:Issuer"],
                audience: _configuration["Jwt:Audience"],
                claims: claims,
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: credentials
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

    }
}
