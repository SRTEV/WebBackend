using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using TransportApi.Models;
using TransportApi.Services;
using Microsoft.AspNetCore.Authorization;

namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class UserController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly IEmailService _emailService;

        // Czas ważności linku do resetu hasła — zapisany w samym tokenie (claim exp), bez dodatkowej kolumny w bazie
        private static readonly TimeSpan ResetLinkLifetime = TimeSpan.FromMinutes(15);
        private const string PasswordResetPurpose = "password_reset";

        public UserController(AppDbContext context, IConfiguration configuration, IEmailService emailService)
        {
            _context = context;
            _configuration = configuration;
            _emailService = emailService;
        }

        // GET: api/User
        // Lista użytkowników dostępna wyłącznie dla administratora
        [Authorize(Roles = "Admin")]
        [HttpGet]
        public async Task<ActionResult<IEnumerable<User>>> GetUsers()
        {
            var users = await _context.Users
                .Include(u => u.Role)
                .Where(u => u.Deleted == false || u.Deleted == null)
                .ToListAsync();

            return Ok(users);
        }

        // GET: api/User/5
        [Authorize]
        [HttpGet("{id}")]
        public async Task<ActionResult<UserDto>> GetUser(int id)
        {
            // Dane konta może pobrać jego właściciel albo administrator
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!int.TryParse(userIdClaim, out int authenticatedUserId))
            {
                return Unauthorized(new { message = "Invalid user identity" });
            }

            if (authenticatedUserId != id && !User.IsInRole("Admin"))
            {
                return Forbid();
            }

            var user = await _context.Users.FindAsync(id);

            if (user == null || user.Deleted == true)
            {
                return NotFound();
            }

            // DTO bez hasha hasła i tokenu resetu
            return Ok(UserDto.FromUser(user));
        }

        // POST: api/User/Delete/5
        [HttpPost("Delete/{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteUser(int id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            user.Deleted = true;
            user.UpdatedAt = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok(new { message = "User deleted successfully" });
        }

        [HttpPost("App/Delete")]
        [Authorize]
        public async Task<IActionResult> DeleteUser([FromBody] DeleteUserRequest request)
        {

            if (request == null || string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest(new { message = "Password is required" });
            }

            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!int.TryParse(userIdClaim, out int authenticatedUserId))
            {
                return Unauthorized(new { message = "Invalid user identity" });
            }

            var user = await _context.Users.FindAsync(authenticatedUserId);

            if (user == null || user.Deleted == true)
            {
                return NotFound(new { message = "User not found" });
            }

            bool isPasswordValid = BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash);

            if (!isPasswordValid)
            {
                return Unauthorized(new { message = "Incorrect password" });
            }
            user.Deleted = true;
            user.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok(new { message = "User deleted successfully" });
        }


        // POST: api/User/ChangeRole/5
        [HttpPost("ChangeRole/{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ChangeRole(int id, [FromBody] ChangeRoleRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.RoleName))
            {
                return BadRequest(new { message = "Role name is required" });
            }

            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            var role = await _context.Set<Role>().FirstOrDefaultAsync(r => r.RoleName == request.RoleName);
            if (role == null)
            {
                return BadRequest(new { message = "Invalid role name" });
            }

            user.RoleId = role.Id;
            user.UpdatedAt = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok(new { message = $"Role changed successfully to {request.RoleName}" });
        }

        // POST: api/User/Block/5
        [HttpPost("Block/{id}")]
        // Blokowanie konta może wykonać wyłącznie administrator
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> BlockUser(int id, [FromBody] BlockRequest request)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            user.IsBlocked = true;
            user.BlockedReason = request.Reason;
            user.UpdatedAt = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok(new { message = "User blocked successfully" });
        }

        // POST: api/User/Unblock/5
        [HttpPost("Unblock/{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> UnblockUser(int id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            user.IsBlocked = false;
            user.BlockedReason = null;
            user.UpdatedAt = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok(new { message = "User unblocked successfully" });
        }

        // POST: api/User/login
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            var user = await _context.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.Email == request.Email);
            bool isPasswordValid = user != null && BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash);

            if (user == null || !isPasswordValid)
            {
                return Unauthorized(new { message = "Invalid email or password" });
            }

            if (user.Deleted == true)
            {
                return Unauthorized(new { message = "This user account is deleted." });
            }

            // Kontrola blokady konta: zablokowany użytkownik nie otrzymuje tokenu JWT
            if (AccountBlockGuard.IsBlocked(user))
            {
                return AccountBlockGuard.BlockedResult(user);
            }

            var secretKey = _configuration["Jwt:Key"];
            if (string.IsNullOrEmpty(secretKey))
            {
                return StatusCode(500, new { message = "JWT Secret Key is not configured on the server." });
            }

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var claims = new[]
            {
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new Claim(ClaimTypes.Email, user.Email),
        new Claim(ClaimTypes.Role, user.Role?.RoleName ?? "User"),
        new Claim("roleId", user.RoleId.ToString())
    };

            var token = new JwtSecurityToken(
                issuer: _configuration["Jwt:Issuer"],
                audience: _configuration["Jwt:Audience"],
                claims: claims,
                expires: DateTime.Now.AddDays(5),
                signingCredentials: creds
            );

            var tokenString = new JwtSecurityTokenHandler().WriteToken(token);

            return Ok(new
            {
                message = "Login successful",
                token = tokenString,
                id = user.Id,
                userId = user.Id,
                name = user.Name,
                email = user.Email,
                role = user.Role?.RoleName,
                roleId = user.RoleId
            });
        }

        [HttpPost("register/app")]
        public async Task<IActionResult> RegisterApp([FromBody] RegisterRequest request)
        {
            var existingUser = await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);
            if (existingUser != null)
            {
                return BadRequest(new { message = "User with this email already exists" });
            }

            string passwordHash = BCrypt.Net.BCrypt.HashPassword(request.Password);
            var user = new User
            {
                Name = request.Name,
                PasswordHash = passwordHash,
                Email = request.Email,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now,
                Deleted = false,
                OustandingBalances = 0,
                RoleId = 1
            };

            _context.Users.Add(user);
            await _context.SaveChangesAsync();

            var secretKey = _configuration["Jwt:Key"];
            if (string.IsNullOrEmpty(secretKey))
            {
                return StatusCode(500, new { message = "JWT Secret Key is not configured on the server." });
            }

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var claims = new[] {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Email, user.Email),
                new Claim(ClaimTypes.Role, "User")
            };

            var token = new JwtSecurityToken(
                issuer: _configuration["Jwt:Issuer"],
                audience: _configuration["Jwt:Audience"],
                claims: claims,
                expires: DateTime.Now.AddDays(7),
                signingCredentials: creds
            );

            var tokenString = new JwtSecurityTokenHandler().WriteToken(token);

            return Ok(new
            {
                message = "User registered successfully",
                id = user.Id,
                email = user.Email,
                role = "User",
                token = tokenString
            });
        }



        // POST: api/User/ResetPassword
        [HttpPost("ResetPassword")]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request)
        {

            var defaultResponse = Ok(new { message = "If the email exists in  system, a password reset link will be sent to it." });


            if (string.IsNullOrWhiteSpace(request?.Email))
            {
                return defaultResponse;
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);

            if (user == null)
            {
                return defaultResponse;
            }
            var resetToken = CreatePasswordResetToken(user);
            if (resetToken == null)
            {
                return StatusCode(500, new { message = "JWT Secret Key is not configured on the server." });
            }
            user.ResetLink = resetToken;

            try
            {
                await _context.SaveChangesAsync();
                await _emailService.SendResetPasswordEmail(user.Email, user.ResetLink);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"EMAIL ERROR: {ex.Message}");
                if (ex.InnerException != null)
                    Console.WriteLine($"INNER EXCEPTION: {ex.InnerException.Message}");
            }

            return defaultResponse;
        }

        // POST: api/User/ChangePassword
        [HttpPost("ChangePassword")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
        {
            // Sprawdzamy podpis, termin ważności (15 min) i przeznaczenie tokenu
            var resetUserId = ValidatePasswordResetToken(request?.Token);
            if (resetUserId == null)
            {
                return BadRequest(new { message = "Invalid or expired token" });
            }

            // Token musi być tym ostatnio wysłanym (jednorazowy): po użyciu Reset_link jest czyszczony
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == resetUserId && u.ResetLink == request!.Token);

            if (user == null)
            {
                return NotFound(new { message = "Invalid or expired token" });
            }

            user.ResetLink = null;

            return await UpdatePasswordAsync(user, request.NewPassword);
        }

        // POST: api/User/ChangeAccountInfo — zmiana danych zalogowanego użytkownika (id z tokenu JWT).
        [HttpPost("ChangeAccountInfo")]
        [Authorize]
        public async Task<IActionResult> ChangeAccountInfo([FromBody] ChangeAccountInfoRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int id))
                return Unauthorized(new { message = "Invalid user identity" });

            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            user.Name = request.Name;
            user.Email = request.Email;
            user.UpdatedAt = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok(new { message = "Account information updated successfully" });
        }

        // POST: api/User/ChangeLoggedPassword — zmiana hasła zalogowanego użytkownika (id z tokenu JWT).
        [HttpPost("ChangeLoggedPassword")]
        [Authorize]
        public async Task<IActionResult> ChangeLoggedPassword([FromBody] ChangePasswordRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int id))
                return Unauthorized(new { message = "Invalid user identity" });

            var user = await _context.Users.FindAsync(id);

            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            return await UpdatePasswordAsync(user, request.NewPassword);
        }


        // Token resetu hasła: JWT podpisany kluczem Jwt:Key, z claimami sub (id użytkownika) i purpose=password_reset.
        // Ma osobny audience, więc nie da się go użyć jako tokenu logowania (Bearer).
        private string? CreatePasswordResetToken(User user)
        {
            var secretKey = _configuration["Jwt:Key"];
            if (string.IsNullOrEmpty(secretKey)) return null;

            var creds = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)), SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken(
                issuer: _configuration["Jwt:Issuer"],
                audience: PasswordResetAudience,
                claims: new[]
                {
                    new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                    new Claim("purpose", PasswordResetPurpose),
                    new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
                },
                expires: DateTime.UtcNow.Add(ResetLinkLifetime),
                signingCredentials: creds);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        // Zwraca id użytkownika z poprawnego, ważnego tokenu resetu albo null
        private int? ValidatePasswordResetToken(string? token)
        {
            var secretKey = _configuration["Jwt:Key"];
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrEmpty(secretKey)) return null;

            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            try
            {
                var principal = handler.ValidateToken(token, new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = _configuration["Jwt:Issuer"],
                    ValidateAudience = true,
                    ValidAudience = PasswordResetAudience,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey))
                }, out _);

                if (principal.FindFirst("purpose")?.Value != PasswordResetPurpose) return null;

                return int.TryParse(principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out int userId)
                    ? userId
                    : null;
            }
            catch (SecurityTokenException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private string PasswordResetAudience => $"{_configuration["Jwt:Audience"]}:password-reset";

        private async Task<IActionResult> UpdatePasswordAsync(User user, string newPassword)
        {
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            user.UpdatedAt = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok(new { message = "Password changed successfully" });
        }
        // Dane użytkownika zwracane przez API (bez PasswordHash i ResetLink)
        public class UserDto
        {
            public int Id { get; set; }
            public string Name { get; set; } = null!;
            public string Email { get; set; } = null!;
            public DateTime CreatedAt { get; set; }
            public DateTime? UpdatedAt { get; set; }
            public bool? Deleted { get; set; }
            public decimal OustandingBalances { get; set; }
            public bool? IsBlocked { get; set; }
            public string? BlockedReason { get; set; }
            public int RoleId { get; set; }
            public int? CardId { get; set; }

            public static UserDto FromUser(User user) => new UserDto
            {
                Id = user.Id,
                Name = user.Name,
                Email = user.Email,
                CreatedAt = user.CreatedAt,
                UpdatedAt = user.UpdatedAt,
                Deleted = user.Deleted,
                OustandingBalances = user.OustandingBalances,
                IsBlocked = user.IsBlocked,
                BlockedReason = user.BlockedReason,
                RoleId = user.RoleId,
                CardId = user.CardId
            };
        }

        public class DeleteUserRequest
        {
            public string Password { get; set; }
        }

        public class LoginRequest
        {
            public string Email { get; set; } = null!;
            public string Password { get; set; } = null!;
        }

        public class RegisterRequest
        {
            public string Email { get; set; } = null!;
            public string Password { get; set; } = null!;
            public string Name { get; set; } = null!;
        }

        public class ChangePasswordRequest
        {
            public string NewPassword { get; set; } = null!;
            public string Token { get; set; } = null!;
        }

        public class ResetPasswordRequest
        {
            public string Email { get; set; } = null!;
        }

        public class ChangeRoleRequest
        {
            public string RoleName { get; set; } = null!;
        }

        public class BlockRequest
        {
            public string Reason { get; set; } = null!;
        }


        public class ChangeAccountInfoRequest
        {
            public string Name { get; set; } = null!;
            public string Email { get; set; } = null!;
        }
    }
}