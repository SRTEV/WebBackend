using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using TransportApi.Services;
using Microsoft.AspNetCore.Authorization;

namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class RewardTypeController : ControllerBase
    {
        private readonly AppDbContext _context;
        public RewardTypeController(AppDbContext context)
        {
            _context = context;
        }

        // GET: api/RewardType
        [HttpGet]
        public async Task<ActionResult<IEnumerable<RewardType>>> GetRewardTypes()
        {
            var rewardTypes = await _context.RewardTypes.ToListAsync();

            return Ok(rewardTypes);
        }

        // GET: api/RewardType/5
        [HttpGet("{id}")]
        public async Task<ActionResult<RewardType>> GetRewardType(int id)
        {
            var rewardType = await _context.RewardTypes.FindAsync(id);

            if (rewardType == null)
            {
                return NotFound();
            }

            return Ok(rewardType);
        }

        // POST: api/RewardType
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<RewardType>> PostRewardType(RewardType rewardType)
        {
            // Walidacja (zasady w CompetitionRewards): znana nazwa nagrody, Unit = dodatnia liczba,
            // dla "free ride" Unit = ID istniejącego planu taryfowego dla typu pojazdu wyzwania.
            var competition = await _context.Competitions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == rewardType.CompetitionId);
            if (competition == null)
                return BadRequest(new { message = "Competition not found." });

            var kind = CompetitionRewards.KindOf(rewardType.Name);
            if (kind == RewardKind.None)
                return BadRequest(new { message = $"Unknown reward type '{rewardType.Name}'. Allowed: free km, discount, free ride." });
            if (!int.TryParse(rewardType.Unit, out var value) || value <= 0)
                return BadRequest(new { message = "Unit must be a positive whole number." });
            if (kind == RewardKind.Discount && value > 100)
                return BadRequest(new { message = "Discount cannot exceed 100%." });
            if (kind == RewardKind.FreeRide &&
                !await _context.RentalPlans.AnyAsync(p => p.Id == value && p.VehicleTypeId == competition.VehicleTypeId))
                return BadRequest(new { message = $"Rental plan {value} does not exist for this vehicle type." });

            rewardType.Id = 0;
            rewardType.Competition = null!;

            _context.RewardTypes.Add(rewardType);
            
            await _context.SaveChangesAsync();

            return CreatedAtAction(nameof(GetRewardType), new { id = rewardType.Id }, rewardType);
        }
    }
}