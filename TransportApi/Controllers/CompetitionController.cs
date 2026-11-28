using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using Microsoft.AspNetCore.Authorization;   
using System.Security.Claims;
using TransportApi.Services;
namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class CompetitionController : ControllerBase
    {
        private readonly AppDbContext _context;

        public CompetitionController(AppDbContext context)
        {
            _context = context;
        }

        // GET: api/Competition
        [HttpGet]
        public async Task<IActionResult> GetCompetitions()
        {
            try
            {
                var competitions = await _context.Competitions
                    .Include(c => c.VehicleType)
                    .Include(c => c.GoalTypes)
                    .Include(c => c.RewardTypes)
                    .Select(c => new
                    {
                        c.Id,
                        StartDate = c.StartDate.ToString("yyyy-MM-dd"),
                        EndDate = c.EndDate.ToString("yyyy-MM-dd"),
                        Description = c.Description ?? "",
                        c.GoalValue,
                        c.VehicleTypeId,
                        VehicleTypeName = c.VehicleType != null ? c.VehicleType.Name : "",
                        GoalTypes = c.GoalTypes.Select(g => new { g.Id, Name = g.Name ?? "" }),
                        RewardTypes = c.RewardTypes.Select(r => new { r.Id, Name = r.Name ?? "", Unit = r.Unit ?? "" })
                    })
                    .ToListAsync();

                return Ok(competitions);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error." });
            }
        }

        // GET: api/Competition/5
        [HttpGet("{id}")]
        public async Task<IActionResult> GetCompetition(int id)
        {
            var c = await _context.Competitions
                .Include(c => c.VehicleType)
                .Include(c => c.GoalTypes)
                .Include(c => c.RewardTypes)
                .FirstOrDefaultAsync(x => x.Id == id);

            if (c == null) return NotFound();

            return Ok(new
            {
                c.Id,
                StartDate = c.StartDate.ToString("yyyy-MM-dd"),
                EndDate = c.EndDate.ToString("yyyy-MM-dd"),
                Description = c.Description ?? "",
                c.GoalValue,
                c.VehicleTypeId,
                VehicleTypeName = c.VehicleType?.Name ?? "",
                GoalTypes = c.GoalTypes.Select(g => new { g.Id, Name = g.Name ?? "" }),
                RewardTypes = c.RewardTypes.Select(r => new { r.Id, Name = r.Name ?? "", Unit = r.Unit ?? "" })
            });
        }
[HttpGet("latest/{vehicleTypeId}")]
[Authorize]
        public async Task<IActionResult> GetLatestCompetition(int vehicleTypeId)
        {
            var currentDate = DateOnly.FromDateTime(DateTime.UtcNow);
            var competition = await _context.Competitions
                .Include(c => c.VehicleType)
                .Include(c => c.GoalTypes)
                .Include(c => c.RewardTypes)
                .Where(c => c.VehicleTypeId == vehicleTypeId && c.StartDate <= currentDate && c.EndDate >= currentDate)
                .OrderByDescending(c => c.StartDate)
                .FirstOrDefaultAsync();

            bool isEnded = false;

            if (competition == null)
            {
                competition = await _context.Competitions
                    .Include(c => c.VehicleType)
                    .Include(c => c.GoalTypes)
                    .Include(c => c.RewardTypes)
                    .Where(c => c.VehicleTypeId == vehicleTypeId && c.EndDate < currentDate)
                    .OrderByDescending(c => c.EndDate)
                    .FirstOrDefaultAsync();

                if (competition != null)
                {
                    isEnded = true; 
                }
            }

    
            if (competition == null)
            {
                return NotFound(new { message = "Challenge not found" });
            }
            return Ok(new
            {
                competition.Id,
                StartDate = competition.StartDate.ToString("yyyy-MM-dd"),
                EndDate = competition.EndDate.ToString("yyyy-MM-dd"),
                Description = competition.Description ?? "",
                competition.GoalValue,
                competition.VehicleTypeId,
                VehicleTypeName = competition.VehicleType?.Name ?? "",
                IsEnded = isEnded, // true — якщо завершився, false — якщо активний
                GoalTypes = competition.GoalTypes.Select(g => new { g.Id, Name = g.Name ?? "" }),
                RewardTypes = competition.RewardTypes.Select(r => new { r.Id, Name = r.Name ?? "", Unit = r.Unit ?? "" })
            });
        }

        // POST: api/Competition
        // Cele i nagrody nowego wyzwania są zawsze NOWYMI wierszami Goal_type / Reward_type (kopia nazwy i Unit),
        // także gdy panel administratora wskaże istniejący wiersz po ID — dzięki temu poprzednie wyzwanie
        // nie traci swoich celów i nagród.
        // Na danym typie pojazdu działa tylko jedno wyzwanie: wcześniejsze, które jeszcze trwa, kończy się dzień przed startem nowego.
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> PostCompetition([FromBody] Competition competition)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            var error = await ValidateCompetitionAsync(competition);
            if (error != null) return BadRequest(new { message = error });

            var (goals, rewards, itemsError) = await BuildGoalsAndRewardsAsync(competition.GoalTypes, competition.RewardTypes, competition.VehicleTypeId);
            if (itemsError != null) return BadRequest(new { message = itemsError });

            var conflict = await CloseOverlappingCompetitionsAsync(competition.VehicleTypeId, competition.StartDate, competition.EndDate, exceptId: null);
            if (conflict != null) return Conflict(new { message = conflict });

            competition.Id = 0;
            competition.VehicleType = null!;
            competition.UsersResults = new List<UsersResult>();
            competition.GoalTypes = goals;
            competition.RewardTypes = rewards;

            _context.Competitions.Add(competition);
            await _context.SaveChangesAsync();

            return CreatedAtAction(nameof(GetCompetition), new { id = competition.Id }, competition);
        }

        // PUT: api/Competition/5
        [HttpPut("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> PutCompetition(int id, [FromBody] Competition competition)
        {
            if (id != competition.Id)
            {
                return BadRequest("ID mismatch");
            }

            var existingComp = await _context.Competitions
                .Include(c => c.GoalTypes)
                .Include(c => c.RewardTypes)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (existingComp == null)
            {
                return NotFound();
            }

            var error = await ValidateCompetitionAsync(competition);
            if (error != null) return BadRequest(new { message = error });

            var (goals, rewards, itemsError) = await BuildGoalsAndRewardsAsync(competition.GoalTypes, competition.RewardTypes, competition.VehicleTypeId);
            if (itemsError != null) return BadRequest(new { message = itemsError });

            var conflict = await CloseOverlappingCompetitionsAsync(competition.VehicleTypeId, competition.StartDate, competition.EndDate, exceptId: id);
            if (conflict != null) return Conflict(new { message = conflict });

            existingComp.StartDate = competition.StartDate;
            existingComp.EndDate = competition.EndDate;
            existingComp.Description = competition.Description;
            existingComp.GoalValue = competition.GoalValue;
            existingComp.VehicleTypeId = competition.VehicleTypeId;

            _context.GoalTypes.RemoveRange(existingComp.GoalTypes);
            _context.RewardTypes.RemoveRange(existingComp.RewardTypes);

            foreach (var g in goals) existingComp.GoalTypes.Add(g);
            foreach (var r in rewards) existingComp.RewardTypes.Add(r);

            await _context.SaveChangesAsync();
            return NoContent();
        }

        private async Task<string?> ValidateCompetitionAsync(Competition competition)
        {
            if (competition.StartDate > competition.EndDate)
                return "Start date must not be later than end date.";

            if (!await _context.VehicleTypes.AnyAsync(v => v.Id == competition.VehicleTypeId))
                return "Vehicle type not found.";

            return null;
        }

        // Tworzy nowe wiersze celów i nagród na podstawie danych z panelu (ID istniejącego wiersza albo nazwa/Unit).
        private async Task<(List<GoalType> goals, List<RewardType> rewards, string? error)> BuildGoalsAndRewardsAsync(
            IEnumerable<GoalType>? incomingGoals, IEnumerable<RewardType>? incomingRewards, int vehicleTypeId)
        {
            var goals = new List<GoalType>();
            foreach (var g in incomingGoals ?? Enumerable.Empty<GoalType>())
            {
                // Nazwa z panelu ma pierwszeństwo; gdy panel poda tylko ID, kopiujemy typ istniejącego wiersza.
                // Dozwolone wyłącznie "Marathon" / "Expedition" (bez sufiksów).
                string? name = g.Name;
                if (string.IsNullOrWhiteSpace(name) && g.Id > 0)
                {
                    var existing = await _context.GoalTypes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == g.Id);
                    var kindOfExisting = CompetitionRewards.GoalKind(existing?.Name);
                    if (kindOfExisting != null) name = kindOfExisting;
                }
                if (string.IsNullOrWhiteSpace(name)) continue;

                if (CompetitionRewards.GoalKind(name) == null)
                    return (goals, new List<RewardType>(), $"Unknown goal type '{name}'. Allowed: {string.Join(", ", CompetitionRewards.AllowedGoals)}.");

                goals.Add(new GoalType { Name = CompetitionRewards.GoalKind(name)! });
            }

            var rewards = new List<RewardType>();
            foreach (var r in incomingRewards ?? Enumerable.Empty<RewardType>())
            {
                string? name = r.Name;
                string? unit = r.Unit;
                if (r.Id > 0)
                {
                    var existing = await _context.RewardTypes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == r.Id);
                    if (existing != null)
                    {
                        name = string.IsNullOrWhiteSpace(name) ? existing.Name : name;
                        unit = string.IsNullOrWhiteSpace(unit) ? existing.Unit : unit;
                    }
                }
                if (string.IsNullOrWhiteSpace(name)) continue;

                var unitError = await ValidateRewardAsync(name, unit, vehicleTypeId);
                if (unitError != null) return (goals, rewards, unitError);

                rewards.Add(new RewardType { Name = name.Trim(), Unit = unit!.Trim() });
            }

            return (goals, rewards, null);
        }

        private async Task<string?> ValidateRewardAsync(string name, string? unit, int vehicleTypeId)
        {
            var kind = CompetitionRewards.KindOf(name);
            if (kind == RewardKind.None)
                return $"Unknown reward type '{name}'. Allowed: free km, discount, free ride.";

            if (!int.TryParse(unit, out var value) || value <= 0)
                return $"Reward '{name}': Unit must be a positive whole number.";

            if (kind == RewardKind.Discount && value > 100)
                return $"Reward '{name}': discount cannot exceed 100%.";

            if (kind == RewardKind.FreeRide &&
                !await _context.RentalPlans.AnyAsync(p => p.Id == value && p.VehicleTypeId == vehicleTypeId))
                return $"Reward '{name}': rental plan {value} does not exist for this vehicle type.";

            return null;
        }

        // Jedno aktywne wyzwanie na typ pojazdu: wyzwanie, które zaczęło się wcześniej i nachodzi na nowe,
        // kończy się dzień przed startem nowego (finalizator rozliczy je jako zakończone).
        // Wyzwanie zaplanowane na później, które nachodzi na nowe, to konflikt (409).
        private async Task<string?> CloseOverlappingCompetitionsAsync(int vehicleTypeId, DateOnly start, DateOnly end, int? exceptId)
        {
            var overlapping = await _context.Competitions
                .Where(c => c.VehicleTypeId == vehicleTypeId
                         && (exceptId == null || c.Id != exceptId)
                         && c.StartDate <= end
                         && c.EndDate >= start)
                .ToListAsync();

            var laterOne = overlapping.FirstOrDefault(c => c.StartDate >= start);
            if (laterOne != null)
                return $"Another challenge (ID {laterOne.Id}) for this vehicle type is planned from {laterOne.StartDate:yyyy-MM-dd} to {laterOne.EndDate:yyyy-MM-dd}.";

            foreach (var old in overlapping)
            {
                old.EndDate = start.AddDays(-1);
            }

            return null;
        }

    // GET: api/Competition/UserResults — wyniki zalogowanego użytkownika (id z tokenu JWT).
    [HttpGet("UserResults")]
    [Authorize]
    public async Task<IActionResult> GetAllUserResults()
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            return Unauthorized(new { message = "Invalid user identity." });

        var userResults = await _context.UsersResults
            .Where(ur => ur.UserId == userId)
            .Include(ur => ur.Competition)
                .ThenInclude(c => c.VehicleType)
            .Include(ur => ur.Competition)
                .ThenInclude(c => c.RewardTypes)
            .AsNoTracking()
            .ToListAsync();

        // Brak wyników = pusta lista (200), a nie 404
        var responseList = userResults.Select(userResult =>
        {
            var rewards = userResult.Competition?.RewardTypes?.ToList() ?? new List<RewardType>();
            // Te same zasady co w CompetitionFinalizerBackgroundService i RentalPaymentService
            var matchedReward = CompetitionRewards.RewardForRank(rewards, userResult.Rank);

            return new
            {
                userResult.Id,
                userResult.UserId,
                userResult.CompetitionId,
                userResult.Score,
                Rank = userResult.Rank ?? 0,
                userResult.RewardAmount,
                paymentId = userResult.PaymentId,
                rewardName = matchedReward?.Name ?? "No reward",
                rewardUnit = matchedReward?.Unit ?? "0",
                challengeTypeName = userResult.Competition?.Description ?? "Challenge",
                vehicleTypeName = userResult.Competition?.VehicleType?.Name ?? "",
                startDate = userResult.Competition?.StartDate.ToString("yyyy-MM-dd"),
                endDate = userResult.Competition?.EndDate.ToString("yyyy-MM-dd")
            };
        }).ToList();

        return Ok(responseList);
    }
        

        
        }
    }

