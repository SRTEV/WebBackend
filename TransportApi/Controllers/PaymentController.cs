using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Stripe;
using TransportApi.Models;
using Microsoft.AspNetCore.Authorization;
using TransportApi.Services;
using System.Security.Claims;

namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PaymentController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly IWebHostEnvironment _environment;
        private readonly ILogger<PaymentController> _logger;
        private readonly RentalPaymentService _rentalPaymentService;

        private const string NoPaymentMethodErrorCode = "payment_method_missing";
        private const string NoPaymentMethodMessage =
            "No valid payment method. Please add a payment card in your profile.";

        public PaymentController(AppDbContext context, IConfiguration configuration,
            IWebHostEnvironment environment, ILogger<PaymentController> logger,
            RentalPaymentService rentalPaymentService)
        {
            _context = context;
            _configuration = configuration;
            _environment = environment;
            _logger = logger;
            _rentalPaymentService = rentalPaymentService;

            StripeConfiguration.ApiKey = _configuration["STRIPE"];
        }

        // Lista płatności — wyłącznie administrator
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> GetPayments()
        {
            return Ok(await _context.Payments.ToListAsync());
        }

        [HttpGet("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> GetPayment(int id)
        {
            var payment = await _context.Payments.FindAsync(id);
            if (payment == null) return NotFound();
            return Ok(payment);
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> PostPayment(Payment payment)
        {
            _context.Payments.Add(payment);
            await _context.SaveChangesAsync();
            return CreatedAtAction(nameof(GetPayment), new { id = payment.Id }, payment);
        }

        // POST: api/Payment/pay/{rentalId}/{userId}
        // Płatność jest pobierana automatycznie w RentalController.EndRental.
        // Ten endpoint zostaje dla zgodności: użytkownik jest brany z tokenu JWT (userId z URL jest ignorowany),
        // wypożyczenie musi należeć do użytkownika i być zakończone, a ponowna płatność za to samo wypożyczenie jest blokowana.
        [HttpPost("pay/{rentalId}/{userId?}")]
        [Authorize]
        public async Task<IActionResult> Pay(int rentalId, int? userId)
        {
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!int.TryParse(userIdClaim, out int authenticatedUserId))
                return Unauthorized(new { message = "Invalid user identity." });

            var rental = await _context.Rentals.AsNoTracking().FirstOrDefaultAsync(r => r.Id == rentalId);
            if (rental == null) return NotFound(new { message = "Rental not found." });
            if (rental.UserId != authenticatedUserId) return Forbid();

            try
            {
                var result = await _rentalPaymentService.ChargeRentalAsync(rentalId);
                return ToActionResult(result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Payment for rental {RentalId} failed.", rentalId);
                return StatusCode(500, new { message = "Internal server error during payment." });
            }
        }

        private IActionResult ToActionResult(RentalPaymentResult result)
        {
            if (result.AlreadyPaid)
                return Conflict(new { message = result.Message, paymentId = result.PaymentId, status = result.Status });
            if (result.Status == "NotFound")
                return NotFound(new { message = result.Message });
            if (result.Status == "NotEnded")
                return BadRequest(new { message = result.Message });
            if (!result.Success)
                return BadRequest(new { message = result.Message, errorCode = result.ErrorCode, paymentId = result.PaymentId, calculatedAmount = result.CalculatedAmount });
            if (result.Status == "Processing")
                return Accepted(new { message = result.Message, paymentId = result.PaymentId, calculatedAmount = result.Amount });
            return Ok(new { message = result.Message, finalAmount = result.Amount, paymentId = result.PaymentId });
        }

        [HttpPost("OutstandingBalance/{userId}")]
        [Authorize]
        public async Task<IActionResult> PayOutstandingBalance(int userId)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var user = await _context.Users
                    .Include(u => u.Card)
                    .FirstOrDefaultAsync(u => u.Id == userId);

                if (user == null) return NotFound(new { message = "User not found." });

                decimal outstandingAmount = user.OustandingBalances;

                if (outstandingAmount <= 0)
                {
                    return BadRequest(new { message = "No outstanding balance to pay." });
                }

                // Brak prawidłowej metody płatności użytkownika => komunikat, bez zastępowania testową kartą.
                var (stripePaymentMethodId, stripeCustomerId) = _rentalPaymentService.ResolvePaymentMethod(user);
                if (stripePaymentMethodId == null)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new { message = NoPaymentMethodMessage, errorCode = NoPaymentMethodErrorCode, calculatedAmount = outstandingAmount });
                }

                decimal amountToCharge = Math.Max(2.00m, Math.Round(outstandingAmount, 2));
                long amountInCents = (long)(amountToCharge * 100);

                var options = new PaymentIntentCreateOptions
                {
                    Amount = amountInCents,
                    Currency = "pln",
                    PaymentMethod = stripePaymentMethodId,
                    Customer = stripeCustomerId,
                    Confirm = true,
                    AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                    {
                        Enabled = true,
                        AllowRedirects = "never"
                    }
                };

                if (stripeCustomerId != null) options.OffSession = true;

                var service = new PaymentIntentService();
                var paymentIntent = await service.CreateAsync(options);

                if (paymentIntent.Status == "succeeded")
                {
                    user.OustandingBalances = 0;
                    _context.Users.Update(user);
                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    return Ok(new { message = $"Outstanding balance of {outstandingAmount} PLN paid successfully.", finalAmountPaid = outstandingAmount });
                }
                else if (paymentIntent.Status == "requires_action" || paymentIntent.Status == "processing")
                {
                    await transaction.CommitAsync();
                    return Accepted(new { message = "Payment requires further action.", calculatedAmount = outstandingAmount });
                }
                else
                {
                    await transaction.CommitAsync();
                    return BadRequest(new { message = "Payment failed or card declined.", calculatedAmount = outstandingAmount });
                }
            }
            catch (StripeException ex)
            {
                await transaction.RollbackAsync();
                _logger.LogWarning("Stripe error while paying outstanding balance: {StripeErrorCode}", ex.StripeError?.Code);
                return StatusCode(400, new { message = "Stripe error during payment.", stripeErrorCode = ex.StripeError?.Code });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Outstanding balance payment failed.");
                return StatusCode(500, new { message = "Internal server error." });
            }
        }
    }
}