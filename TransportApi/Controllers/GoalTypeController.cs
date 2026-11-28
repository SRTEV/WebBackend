using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using Microsoft.AspNetCore.Authorization;

namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class GoalTypeController : ControllerBase
    {
        private readonly AppDbContext _context;

        public GoalTypeController(AppDbContext context)
        {
            _context = context;
        }

        // GET: api/GoalType
        [HttpGet]
        public async Task<IActionResult> GetGoalTypes()
        {
            try
            {
                var goalTypes = await _context.GoalTypes
                    .Select(g => new 
                    { 
                        id = g.Id, 
                        name = g.Name 
                    })
                    .ToListAsync();

                return Ok(goalTypes);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error." });
            }
        }

        // GET: api/GoalType/5
        [HttpGet("{id}")]
        public async Task<IActionResult> GetGoalType(int id)
        {
            var goalType = await _context.GoalTypes
                .Where(g => g.Id == id)
                .Select(g => new { id = g.Id, name = g.Name })
                .FirstOrDefaultAsync();

            if (goalType == null) return NotFound();
            return Ok(goalType);
        }

        // POST: api/GoalType
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<GoalType>> PostGoalType(GoalType goalType)
        {
            _context.GoalTypes.Add(goalType);
            await _context.SaveChangesAsync();
            return CreatedAtAction(nameof(GetGoalType), new { id = goalType.Id }, goalType);
        }
    }
}