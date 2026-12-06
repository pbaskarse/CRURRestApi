using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Authorization;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController(IConfiguration _configuration) : ControllerBase
    {

        public record LoginRequest(string Username, string Password);
        [HttpPost("login")]
        public IActionResult Login([FromBody] LoginRequest request)
        {
            // Replace with real database/Identity user validation
            if (request.Username == "admin" && request.Password == "Password123!")
            {
                var userId = "101";
                var userName = "Baskar";
                var userRole = "User";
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

            return Unauthorized("Invalid credentials");
        }

        [Authorize] // <-- Add this attribute
        [HttpGet("profile")]
        public IActionResult GetProfile()
        {
            // 3. Read the data back on subsequent requests
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var email = User.FindFirstValue(ClaimTypes.Email);
            var name = User.FindFirstValue(ClaimTypes.Name);
            var role = User.FindFirstValue(ClaimTypes.Role);

            if (string.IsNullOrEmpty(userId))
            {
                return Unauthorized(new { message = "Session expired or not logged in" });
            }


            return Ok(new
            {
                Id = userId,
                Name = name,
                Email = email,
                Role = role
            });
        }

        [HttpPost("logout")]
        public IActionResult Logout()
        {
            // 4. Wipe all server-side session data for this user
            //HttpContext.Session.Clear();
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
