using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using TransportApi.Dto;
using TransportApi.Services;
using Microsoft.AspNetCore.Authorization;

namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class ReportController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IEmailService _emailService;
        private readonly ILogger<ReportController> _logger;

        public ReportController(AppDbContext context, IEmailService emailService, ILogger<ReportController> logger)
        {
            _context = context;
            _emailService = emailService;
            _logger = logger;
        }

        // POST: api/Report/{id}/reply
        [HttpPost("{id}/reply")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ReplyToReport(int id, [FromBody] ReplyRequest request)
        {
            if (string.IsNullOrEmpty(request.Email) || string.IsNullOrEmpty(request.Message))
            {
                return BadRequest("Email and Message are required.");
            }

            var report = await _context.Reports.FindAsync(id);
            if (report == null)
            {
                return NotFound($"Report with ID {id} not found.");
            }

            try
            {
                string subject = $"Response to your Report #{id}";
                
                await _emailService.SendReportReplyEmail(request.Email, subject, request.Message);

                report.Status = "Answered"; 
                await _context.SaveChangesAsync();

                return Ok(new { message = "Reply sent successfully." });
            }
            catch (Exception ex)
            {
                // Szczegóły błędu tylko w logu serwera, klient dostaje ogólny komunikat
                _logger.LogError(ex, "Failed to send reply to report {ReportId}.", id);
                return StatusCode(500, new { message = "Internal server error. The reply could not be sent." });
            }
        }

        // GET: api/Report
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<IEnumerable<Report>>> GetReports()
        {
            // Panel administratora: od najnowszych do najstarszych, bez zgłoszeń, na które admin już odpowiedział
            // (Status = "Answered" ustawiany w ReplyToReport albo istniejący wpis w Report_response).
            var reports = await _context.Reports
                .Where(r => (r.Status == null || r.Status != "Answered") && !r.ReportResponses.Any())
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .ToListAsync();
            return Ok(reports);
        }

        // GET: api/Report/5
        [HttpGet("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<Report>> GetReport(int id)
        {
            var report = await _context.Reports.FindAsync(id);
            if (report == null) return NotFound();
            return Ok(report);
        }

        // POST: api/Report
        // Zgłoszenie do supportu może wysłać także niezalogowany użytkownik (formularz na ekranie logowania).
        // Zalogowany użytkownik może utworzyć zgłoszenie tylko we własnym imieniu (UserId z tokenu JWT);
        // administrator może przypisać zgłoszenie np. serwisantowi („Admin Calls”).
        [HttpPost]
        [AllowAnonymous]
        public async Task<ActionResult<Report>> PostReport(Report report)
        {
            if (!User.IsInRole("Admin"))
            {
                if (report.Type == "Admin Calls")
                {
                    return Forbid();
                }

                var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
                report.UserId = int.TryParse(userIdClaim, out int currentUserId) ? currentUserId : null;
            }

            // Ignorujemy obiekty zagnieżdżone z żądania (ochrona przed tworzeniem/zmianą innych encji)
            report.Id = 0;
            report.User = null;
            report.Vehicle = null;
            report.ReportResponses = new List<ReportResponse>();
            _context.Reports.Add(report);
            report.CreatedAt = DateTime.Now;
            report.Status = "NotReviewed";
            await _context.SaveChangesAsync();

            return CreatedAtAction(nameof(GetReport), new { id = report.Id }, report);}

[HttpGet("reportsCount")]
        [Authorize(Roles = "Repairman")]
        public async Task<ActionResult<int>> GetUserReportsCount()
        {
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (userIdClaim == null) return Unauthorized();

            int userId = int.Parse(userIdClaim);
            var email = User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value;

            // Wszystkie raporty wysłane przez tego serwisanta (aplikacja wysyła typ "Repairman",
            // starsza wersja – "Repairman problem"). Pomijamy "Admin Calls" (zlecenia od administratora).
            // Stare wiersze bez UserID dopasowujemy po emailu.
            int count = await _context.Reports
                .Where(r => r.Type != "Admin Calls"
                         && (r.UserId == userId || (r.UserId == null && email != null && r.Email == email)))
                .CountAsync();

            return Ok(count);
        }

[HttpGet("AdminCalls")]
[Authorize(Roles = "Repairman")]
public async Task<ActionResult<IEnumerable<Report>>> GetAdminReports()
{
    var reports = await _context.Reports
        .Where(r => r.Type == "Admin Calls")
        .OrderByDescending(r => r.CreatedAt)
        .ToListAsync();

    return Ok(reports);
}

    }
}
