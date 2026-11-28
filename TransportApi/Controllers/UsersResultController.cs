using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using TransportApi.Services;
using Microsoft.AspNetCore.Authorization;
namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class UsersResultController : ControllerBase
    {
        private readonly AppDbContext _context;

        public UsersResultController(AppDbContext context)
        {
            _context = context;
        }

        // GET: api/UsersResult
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<IEnumerable<UsersResult>>> GetUsersResults()
        {
            return await _context.UsersResults.ToListAsync();
        }

        // GET: api/UsersResult/5
        [HttpGet("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<UsersResult>> GetUsersResult(int id)
        {
            var usersResult = await _context.UsersResults.FindAsync(id);

            if (usersResult == null)
            {
                return NotFound();
            }

            return usersResult;
        }

        // GET: api/UsersResult/leaderboard/5 
        [HttpGet("leaderboard/{competitionId}")]
        [Authorize]
        public async Task<IActionResult> GetLeaderboard(int competitionId)
        {
            var results = await _context.UsersResults
                .AsNoTracking()
                .Where(ur => ur.CompetitionId == competitionId)
                .Include(ur => ur.User)
                .ToListAsync();

            // Równy wynik = to samo miejsce (te same zasady co w CompetitionFinalizerBackgroundService)
            var ranks = CompetitionRewards.ComputeRanks(results.Select(ur => (ur.Id, ur.Score ?? 0)));

            var leaderboard = results
                .OrderBy(ur => ranks[ur.Id]).ThenBy(ur => ur.Id)
                .Select(ur => new
                {
                    Rank = ranks[ur.Id],
                    UserId = ur.UserId,
                    Name = ur.User?.Name ?? "Unknown",
                    Score = ur.Score ?? 0
                })
                .ToList();

            return Ok(leaderboard);
        }



        // POST: api/UsersResult
        // Wyniki liczy serwer (RentalController.EndRental, CompetitionFinalizerBackgroundService).
        // Ręczne dodanie wyniku tylko dla administratora.
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<UsersResult>> PostUsersResult(UsersResult usersResult)
        {
            _context.UsersResults.Add(usersResult);
            await _context.SaveChangesAsync();

            return CreatedAtAction("GetUsersResult", new { id = usersResult.Id }, usersResult);
        }
    }
}