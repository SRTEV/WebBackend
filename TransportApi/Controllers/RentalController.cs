using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using Microsoft.AspNetCore.Authorization;
using TransportApi.Services;
 
namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class RentalController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IWebHostEnvironment _environment;
        private readonly IConfiguration _configuration;
        private readonly RentalPaymentService _rentalPaymentService;
        private readonly ILogger<RentalController> _logger;
 
        public RentalController(AppDbContext context, IWebHostEnvironment environment, IConfiguration configuration,
            RentalPaymentService rentalPaymentService, ILogger<RentalController> logger)
        {
            _context = context;
            _environment = environment;
            _configuration = configuration;
            _rentalPaymentService = rentalPaymentService;
            _logger = logger;
        }
 
        // GET: api/Rental — lista wszystkich wypożyczeń tylko dla administratora
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<IEnumerable<Rental>>> GetRentals()
        {
            // AsNoTracking: model mapuje Vehicle-Rental jako 1:1, a pojazd ma wiele wypożyczeń.
            // Przy śledzeniu encji EF zgłaszał "association has been severed" (HTTP 500).
            var rentals = await _context.Rentals
                .AsNoTracking()
                .Include(r => r.User) 
                .Include(r => r.Vehicle) 
                .ToListAsync();
 
            return Ok(rentals);
        }
 
        // GET: api/Rental/5 — właściciel wypożyczenia albo administrator
        [HttpGet("{id}")]
        [Authorize]
        public async Task<ActionResult<Rental>> GetRental(int id)
        {
            var rental = await _context.Rentals.FindAsync(id);
 
            if (rental == null)
            {
                return NotFound();
            }
 
            if (!User.IsInRole("Admin") && rental.UserId != GetUserIdFromToken())
            {
                return Forbid();
            }
 
            return Ok(rental);
        }
 
        // POST: api/Rental — ręczne tworzenie rekordu tylko dla administratora (aplikacja używa /start)
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<Rental>> PostRental(Rental rental)
        {
            _context.Rentals.Add(rental);
            await _context.SaveChangesAsync();
 
            return CreatedAtAction(nameof(GetRental), new { id = rental.Id }, rental);
        }
 
        [HttpPost("start")]
        [Authorize]
        public async Task<ActionResult<Rental>> StartRental([FromBody] StartRentalDto dto)
        {
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (userIdClaim == null || !int.TryParse(userIdClaim, out int userId))
            {
                return Unauthorized(new { message = "Invalid token user ID." });
            }
 
            var user = await _context.Users
                .Include(u => u.Card)
                .FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null)
            {
                return NotFound(new { message = "User not found." });
            }
 
            // Token JWT może być nadal ważny po zablokowaniu konta, dlatego blokada jest sprawdzana także tutaj
            if (AccountBlockGuard.IsBlocked(user))
            {
                return AccountBlockGuard.BlockedResult(user);
            }
 
            if (user.OustandingBalances != 0)
            {
                return BadRequest(new { message = "Rental denied. Your outstanding balance exceeds" + user.OustandingBalances+ " PLN. Please pay it! " });
            }
            if(user.CardId == null)
            {
                return BadRequest(new { message = "Rental denied. You need to add a payment card before starting a rental." });
            }
            // Karta bez tokenu Stripe (np. zapisana przed usunięciem CVV z bazy) nie jest prawidłową metodą płatności
            if (string.IsNullOrEmpty(user.Card?.StripePaymentMethodId)
                && !StripeTestScenario.IsEnabled(_environment, _configuration))
            {
                return BadRequest(new { message = "Rental denied. Your payment card is not verified. Please add your card again in your profile.", errorCode = "payment_method_missing" });
            }
 
            var vehicle = await _context.Vehicles
                .Include(v => v.VehicleStatus)
                .FirstOrDefaultAsync(v => v.Id == dto.VehicleId);
 
            if (vehicle == null)
            {
                return NotFound(new { message = "Vehicle not found." });
            }
 
            if (vehicle.VehicleStatus?.Name == "Rented")
            {
                return BadRequest(new { message = "This vehicle is already in active rental." });
            }
            else if (vehicle.VehicleStatus?.Name != "Available")
            {
                return BadRequest(new { message = $"Vehicle is unavailable" });
            }
         
            var lastRental = await _context.Rentals
                .Where(r => r.VehicleId == dto.VehicleId && r.EndTime != null)
                .OrderByDescending(r => r.EndTime)
                .AsNoTracking()
                .FirstOrDefaultAsync();
 
            int lastDistanceEnd = lastRental?.DistanceEnd ?? 0;
 
            var rental = new Rental
            {
                VehicleId = dto.VehicleId,
                RentalPlanId = dto.RentalPlanId,
                UserId = userId,
                StartTime = DateTime.UtcNow,
                DistanceStart = lastDistanceEnd
            };
 
            _context.Rentals.Add(rental);
 
            vehicle.VehicleStatusId = 2;
            vehicle.ScanTime = DateTime.UtcNow;
            vehicle.LastActivity = DateTime.UtcNow;
            _context.Entry(vehicle).State = EntityState.Modified;
 
            await _context.SaveChangesAsync();
 
            return CreatedAtAction(nameof(GetRental), new { id = rental.Id }, rental);
        }
 
        // POST: api/Rental/end
        [HttpPost("end")]
        [Authorize]
        public async Task<ActionResult<Rental>> EndRental([FromBody] EndRentalDto dto)
        {
            var currentUserIdFromToken = GetUserIdFromToken();
            if (currentUserIdFromToken == null)
            {
                return Unauthorized(new { message = "Invalid token user ID." });
            }
 
            var rental = await _context.Rentals
                .Include(r => r.Vehicle)
                .FirstOrDefaultAsync(r => r.Id == dto.RentalId);
 
            if (rental == null)
            {
                return NotFound(new { message = "Rental not found." });
            }
 
            if (rental.UserId != currentUserIdFromToken)
            {
                return Forbid();
            }
 
            if (rental.EndTime != null)
            {
                return BadRequest(new { message = "This rental has already been ended." });
            }
 
            var availableStatus = await _context.VehicleStatuses
                .FirstOrDefaultAsync(s => s.Name == "Available");
 
            if (availableStatus == null)
            {
                return StatusCode(500, new { message = "Status 'Available' is not found in the database." });
            }
 
            // Brak łączności z pojazdem: nie można potwierdzić blokady ani miejsca postoju,
            // więc wypożyczenia nie da się zakończyć. Czas przerwy nie jest naliczany (RentalPaymentService).
            if (rental.Vehicle != null && RideConnection.IsSilent(rental.Vehicle.LastActivity, DateTime.UtcNow))
            {
                _logger.LogWarning(
                    "End of rental {RentalId} refused: no connection with vehicle {VehicleId}.",
                    rental.Id, rental.Vehicle.Id);
                return Conflict(new { message = "No connection to the vehicle. The rental cannot be ended now; the timer is paused and this time is not charged. Please try again in a moment." });
            }
 
            var routePoints = await _context.RouteHistories
                .Where(rh => rh.RentalId == rental.Id)
                .OrderBy(rh => rh.RecordedAt)
                .ToListAsync();
 
            double totalDistanceKm = 0.0;
            for (int i = 0; i < routePoints.Count - 1; i++)
            {
                var p1 = routePoints[i];
                var p2 = routePoints[i + 1];
                
                double segmentDistance = CalculateDistance(
                    (double)p1.PositionX, (double)p1.PositionY,
                    (double)p2.PositionX, (double)p2.PositionY
                );
 
                if (segmentDistance > 0.005)
                {
                    totalDistanceKm += segmentDistance;
                }
            }
 
            int distanceMeters = (int)Math.Round(totalDistanceKm * 1000);
 
            int distanceStart = rental.DistanceStart; 
            int distanceEnd = distanceStart + distanceMeters;
 
            var endTime = DateTime.UtcNow;
            var claimed = await _context.Rentals
                .Where(r => r.Id == rental.Id && r.EndTime == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.EndTime, (DateTime?)endTime));
            if (claimed == 0)
            {
                return BadRequest(new { message = "This rental has already been ended." });
            }
 
            rental.EndTime = endTime;
            rental.Distance = distanceMeters;
            rental.DistanceStart = distanceStart;
            rental.DistanceEnd = distanceEnd; 
 
            if (rental.Vehicle != null)
            {
                rental.Vehicle.LastActivity = DateTime.UtcNow;
                rental.Vehicle.VehicleStatusId = availableStatus.Id;
                var lastPoint = routePoints.LastOrDefault();
                if (lastPoint != null)
                {
                    rental.Vehicle.PositionX = lastPoint.PositionX;
                    rental.Vehicle.PositionY = lastPoint.PositionY;
                }
 
                _context.Vehicles.Update(rental.Vehicle);
            }
 
            _context.Rentals.Update(rental);
 
            var currentDate = DateOnly.FromDateTime(DateTime.UtcNow);
            var vehicleTypeId = rental.Vehicle?.VehicleTypeId; 
            var currentUserId = rental.UserId;
            int distanceScore = distanceMeters;
 
            if (vehicleTypeId != null)
            {
                var activeCompetitions = await _context.Competitions
                    .Where(c => c.VehicleTypeId == vehicleTypeId && c.StartDate <= currentDate && c.EndDate >= currentDate)
                    .Include(c => c.GoalTypes)
                    .ToListAsync();
 
                foreach (var competition in activeCompetitions)
                {
                    bool isMarathon = competition.GoalTypes.Any(gt => gt.Name == "Marathon");
                    bool isExpedition = competition.GoalTypes.Any(gt => gt.Name == "Expedition");
 
                    if (!isMarathon && !isExpedition) continue;
 
                    var userResult = await _context.UsersResults
                        .FirstOrDefaultAsync(ur => ur.UserId == currentUserId && ur.CompetitionId == competition.Id);
 
                    if (isMarathon)
                    {
                        if (userResult != null)
                        {
                            userResult.Score += distanceScore;
                            _context.UsersResults.Update(userResult);
                        }
                        else
                        {
                            var newUserResult = new UsersResult
                            {
                                UserId = currentUserId,
                                CompetitionId = competition.Id,
                                Score = distanceScore,
                                Rank = 0,
                                RewardAmount = 0
                            };
                            _context.UsersResults.Add(newUserResult);
                        }
                    }
                    else if (isExpedition)
                    {
                        if (userResult != null)
                        {
                            if (distanceScore > userResult.Score)
                            {
                                userResult.Score = distanceScore;
                                _context.UsersResults.Update(userResult);
                            }
                        }
                        else
                        {
                            var newUserResult = new UsersResult
                            {
                                UserId = currentUserId,
                                CompetitionId = competition.Id,
                                Score = distanceScore,
                                Rank = 0,
                                RewardAmount = 0
                            };
                            _context.UsersResults.Add(newUserResult);
                        }
                    }
                }
            }
 
            await _context.SaveChangesAsync();
 
            RentalPaymentResult? paymentResult = null;
            try
            {
                paymentResult = await _rentalPaymentService.ChargeRentalAsync(rental.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Payment for rental {RentalId} failed after the rental was ended.", rental.Id);
            }
 
            return Ok(new
            {
                message = "Rental ended.",
                rental = new
                {
                    rental.Id,
                    rental.UserId,
                    rental.VehicleId,
                    rental.RentalPlanId,
                    rental.StartTime,
                    rental.EndTime,
                    rental.Distance,
                    rental.DistanceStart,
                    rental.DistanceEnd
                },
                payment = paymentResult == null
                    ? new
                    {
                        success = false,
                        status = "Error",
                        amount = 0m,
                        paymentId = (int?)null,
                        message = "The rental has been ended, but the payment could not be processed. Please try again later.",
                        errorCode = (string?)null
                    }
                    : new
                    {
                        success = paymentResult.Success,
                        status = paymentResult.Status,
                        amount = paymentResult.Success ? paymentResult.Amount : paymentResult.CalculatedAmount,
                        paymentId = paymentResult.PaymentId,
                        message = paymentResult.Message,
                        errorCode = paymentResult.ErrorCode
                    }
            });
        }
 
        private int? GetUserIdFromToken()
        {
            var claim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            return int.TryParse(claim, out int id) ? id : null;
        }
 
 // GET: api/Rental/History — historia zalogowanego użytkownika (id z tokenu JWT).
[HttpGet("History")]
[Authorize]
public async Task<IActionResult> GetRentalHistory()
{
    var userId = GetUserIdFromToken();
    if (userId == null) return Unauthorized(new { message = "Invalid user identity." });
 
    var rentals = await _context.Rentals
        .Where(r => r.UserId == userId)
        .OrderByDescending(r => r.StartTime)
        .AsNoTracking()
        .Select(r => new
        {
            r.Id,
            r.UserId,
            r.StartTime,
            r.EndTime,
            r.Distance,
            vehicle = r.Vehicle == null ? null : new
            {
                r.Vehicle.Id,
                r.Vehicle.VehicleTypeId
            },
            payments = _context.Payments
                .Where(p => p.RentalId == r.Id)
                .OrderBy(p => p.Id)
                .Select(p => new
                {
                    p.Id,
                    p.Amount,
                    p.Status,
                    p.CreatedAt
                })
                .ToList()
        })
        .ToListAsync();
 
    if (rentals.Count == 0)
    {
        return NotFound(new { message = "No rental history found for this user." });
    }
 
    return Ok(rentals);
}
 
        private double CalculateDistance(double lat1, double lon1, double lat2, double lon2)
        {
            var dLat = ToRadians(lat2 - lat1);
            var dLon = ToRadians(lon2 - lon1);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2)) *
                    Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
            return 6371.0 * c; 
        }
 
        private double ToRadians(double angle) => angle * Math.PI / 180.0;
 
        public class StartRentalDto
        {
            public int VehicleId { get; set; }
            public int RentalPlanId { get; set; }
            public int UserId { get; set; }
        }
 
        public class EndRentalDto
        {
            public int RentalId { get; set; }
            public int VehicleId { get; set; } 
        }
    }
}