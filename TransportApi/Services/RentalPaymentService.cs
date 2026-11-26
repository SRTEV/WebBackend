using Microsoft.EntityFrameworkCore;
using Stripe;
using TransportApi.Models;

namespace TransportApi.Services
{
    // Wynik rozliczenia wypożyczenia zwracany do kontrolera.
    public class RentalPaymentResult
    {
        public bool Success { get; set; }
        public bool AlreadyPaid { get; set; }
        public string Status { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public decimal CalculatedAmount { get; set; }
        public int? PaymentId { get; set; }
        public string Message { get; set; } = string.Empty;
        public string? ErrorCode { get; set; }
    }

    // Rozliczenie wypożyczenia po stronie serwera.
    // Wywoływane z RentalController.EndRental PO ustawieniu EndTime i Distance,
    // dzięki czemu kwota liczona jest za faktyczny czas przejazdu, a klient nie może
    // zapłacić przed zakończeniem jazdy ani zapłacić dwa razy za to samo wypożyczenie.
    public class RentalPaymentService
    {
        public const string NoPaymentMethodErrorCode = "payment_method_missing";
        private const string NoPaymentMethodMessage =
            "No valid payment method. Please add a payment card in your profile.";

        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly IWebHostEnvironment _environment;
        private readonly ILogger<RentalPaymentService> _logger;

        public RentalPaymentService(AppDbContext context, IConfiguration configuration,
            IWebHostEnvironment environment, ILogger<RentalPaymentService> logger)
        {
            _context = context;
            _configuration = configuration;
            _environment = environment;
            _logger = logger;

            StripeConfiguration.ApiKey = _configuration["STRIPE"];
        }

        public async Task<RentalPaymentResult> ChargeRentalAsync(int rentalId)
        {
            var rental = await _context.Rentals
                .Include(r => r.RentalPlan)
                .FirstOrDefaultAsync(r => r.Id == rentalId);

            if (rental == null)
                return new RentalPaymentResult { Status = "NotFound", Message = "Rental not found." };

            if (rental.EndTime == null)
                return new RentalPaymentResult { Status = "NotEnded", Message = "The rental has not been ended yet." };

            // Ochrona przed podwójną płatnością: jedno wypożyczenie = jedna płatność
            var existingPayment = await _context.Payments
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.RentalId == rental.Id);
            if (existingPayment != null)
            {
                return new RentalPaymentResult
                {
                    AlreadyPaid = true,
                    Status = existingPayment.Status,
                    Amount = existingPayment.Amount,
                    PaymentId = existingPayment.Id,
                    Message = "This rental has already been settled."
                };
            }

            var user = await _context.Users
                .Include(u => u.Card)
                .FirstOrDefaultAsync(u => u.Id == rental.UserId);

            if (user == null)
                return new RentalPaymentResult { Status = "NotFound", Message = "User not found." };

            var (stripePaymentMethodId, stripeCustomerId) = ResolvePaymentMethod(user);
            bool missingPaymentMethod = false;

            // Kwota liczona za faktyczny czas wypożyczenia (StartTime -> EndTime)
            // pomniejszony o przerwy w łączności z pojazdem (RideConnection.OfflineTimeout).
            var pointTimes = await _context.RouteHistories
                .AsNoTracking()
                .Where(rh => rh.RentalId == rental.Id && rh.RecordedAt != null)
                .Select(rh => rh.RecordedAt!.Value)
                .ToListAsync();
            var pausedTime = RideConnection.GetPausedTime(rental.StartTime, rental.EndTime.Value, pointTimes);
            decimal totalMinutes = (decimal)(rental.EndTime.Value - rental.StartTime - pausedTime).TotalMinutes;
            if (totalMinutes < 1) totalMinutes = 1;

            decimal planPrice = rental.RentalPlan?.Price ?? 10.0m;
            decimal planTimeMinutes = rental.RentalPlan?.Time ?? 30.0m;

            decimal pricePerMinute = planPrice / planTimeMinutes;
            decimal amount = Math.Round(pricePerMinute * totalMinutes, 2);

            if (amount > 0)
            {
                amount = Math.Max(2.00m, amount);
            }

            decimal originalAmount = amount;

            // ===== Nagrody z wyzwań (logika przeniesiona bez zmian z PaymentController.Pay) =====
            var userResult = await _context.UsersResults
                .Where(ur => ur.UserId == user.Id && ur.PaymentId == null && ur.RewardAmount > 0)
                .FirstOrDefaultAsync();

            bool isCoveredByReward = false;

            if (userResult != null && userResult.Rank.HasValue)
            {
                var rewards = await _context.RewardTypes
                    .Where(rt => rt.CompetitionId == userResult.CompetitionId)
                    .OrderBy(rt => rt.Id)
                    .ToListAsync();

                RewardType? matchedReward = null;
                int rank = userResult.Rank.Value;

                if (rank == 1) matchedReward = rewards.ElementAtOrDefault(0);
                else if (rank >= 2 && rank <= 4) matchedReward = rewards.ElementAtOrDefault(1);
                else if (rank >= 5) matchedReward = rewards.ElementAtOrDefault(2);

                if (matchedReward != null)
                {
                    string rewardName = matchedReward.Name?.ToLower().Trim() ?? string.Empty;

                    if (rewardName.Contains("free km"))
                    {
                        decimal freeKmAvailable = userResult.RewardAmount;
                        decimal tripDistanceKm = rental.Distance > 0 ? (decimal)rental.Distance / 1000m : (totalMinutes / 5m);

                        if (tripDistanceKm <= freeKmAvailable)
                        {
                            amount = 0;
                        }
                        else
                        {
                            decimal pricePerKm = tripDistanceKm > 0 ? originalAmount / tripDistanceKm : originalAmount;
                            decimal discountAmount = freeKmAvailable * pricePerKm;

                            amount = originalAmount - discountAmount;
                        }

                        userResult.RewardAmount = 0;
                        isCoveredByReward = true;
                        _context.UsersResults.Update(userResult);
                    }
                    else if (rewardName.Contains("discount"))
                    {
                        decimal discountPercent = userResult.RewardAmount;
                        amount = amount - (amount * discountPercent / 100);
                        userResult.RewardAmount = 0;
                        isCoveredByReward = true;
                        _context.UsersResults.Update(userResult);
                    }
                    else if (rewardName.Contains("free ride"))
                    {
                        if (int.TryParse(matchedReward.Unit, out int rewardPlanId) && rental.RentalPlanId == rewardPlanId)
                        {
                            decimal tariffCoveredAmount = userResult.RewardAmount;
                            amount = amount <= tariffCoveredAmount ? 0 : amount - tariffCoveredAmount;
                            userResult.RewardAmount = 0;
                            isCoveredByReward = true;
                            _context.UsersResults.Update(userResult);
                        }
                    }
                }
            }

            if (amount > 0 && !isCoveredByReward)
            {
                amount = Math.Max(2.00m, Math.Round(amount, 2));
            }
            else if (amount < 0)
            {
                amount = 0;
            }

            string paymentStatus;

            if (amount > 0 && stripePaymentMethodId == null)
            {
                // Użytkownik nie ma prawidłowej metody płatności — nie obciążamy żadnej innej karty.
                paymentStatus = "Failed";
                missingPaymentMethod = true;
            }
            else if (amount > 0)
            {
                paymentStatus = await ChargeStripeAsync(rental, amount, stripePaymentMethodId!, stripeCustomerId);
            }
            else
            {
                paymentStatus = "Completed via Reward";
            }

            var payment = new Payment
            {
                RentalId = rental.Id,
                Amount = amount,
                Status = paymentStatus,
                CreatedAt = DateTime.UtcNow
            };

            _context.Payments.Add(payment);

            if (paymentStatus == "Failed")
            {
                // Wypożyczenie i tak zostaje zakończone — kwota trafia do zadłużenia użytkownika.
                user.OustandingBalances += originalAmount;
                _context.Users.Update(user);
            }

            await _context.SaveChangesAsync();

            if (userResult != null && isCoveredByReward)
            {
                userResult.PaymentId = payment.Id;
                _context.UsersResults.Update(userResult);
                await _context.SaveChangesAsync();
            }

            if (paymentStatus == "Failed")
            {
                return new RentalPaymentResult
                {
                    Status = paymentStatus,
                    Amount = amount,
                    CalculatedAmount = originalAmount,
                    PaymentId = payment.Id,
                    ErrorCode = missingPaymentMethod ? NoPaymentMethodErrorCode : null,
                    Message = missingPaymentMethod
                        ? NoPaymentMethodMessage + " The amount has been added to your outstanding balance."
                        : "Payment failed or card declined. Added to outstanding balance."
                };
            }

            if (paymentStatus == "Processing")
            {
                return new RentalPaymentResult
                {
                    Success = true,
                    Status = paymentStatus,
                    Amount = amount,
                    CalculatedAmount = amount,
                    PaymentId = payment.Id,
                    Message = "Payment requires further action."
                };
            }

            return new RentalPaymentResult
            {
                Success = true,
                Status = paymentStatus,
                Amount = amount,
                CalculatedAmount = amount,
                PaymentId = payment.Id,
                Message = $"Payment processed successfully. Final amount: {amount} PLN."
            };
        }

        private async Task<string> ChargeStripeAsync(Rental rental, decimal amount, string paymentMethodId, string? customerId)
        {
            try
            {
                var options = new PaymentIntentCreateOptions
                {
                    Amount = (long)(amount * 100),
                    Currency = "pln",
                    PaymentMethod = paymentMethodId,
                    Customer = customerId,
                    Confirm = true,
                    AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                    {
                        Enabled = true,
                        AllowRedirects = "never"
                    }
                };

                if (customerId != null) options.OffSession = true;

                // Klucz idempotencji: ponowne wywołanie dla tego samego wypożyczenia nie obciąży karty drugi raz
                var requestOptions = new RequestOptions { IdempotencyKey = $"rental-{rental.Id}-{rental.StartTime.Ticks}" };

                var paymentIntent = await new PaymentIntentService().CreateAsync(options, requestOptions);

                return paymentIntent.Status switch
                {
                    "succeeded" => "Completed",
                    "requires_action" or "processing" => "Processing",
                    _ => "Failed"
                };
            }
            catch (StripeException ex)
            {
                _logger.LogWarning("Stripe payment for rental {RentalId} failed: {StripeErrorCode}",
                    rental.Id, ex.StripeError?.Code);
                return "Failed";
            }
        }

     
        public (string? PaymentMethodId, string? CustomerId) ResolvePaymentMethod(User user)
        {
            var card = user.Card;
            if (card != null
                && !string.IsNullOrEmpty(card.StripePaymentMethodId)
                && card.StripePaymentMethodId.StartsWith("pm_")
                && !string.IsNullOrEmpty(card.StripeCustomerId))
            {
                return (card.StripePaymentMethodId, card.StripeCustomerId);
            }

            if (StripeTestScenario.IsEnabled(_environment, _configuration))
            {
                _logger.LogWarning(
                    "STRIPE TEST SCENARIO: user {UserId} has no payment method, using test payment method {TestPaymentMethod}.",
                    user.Id, StripeTestScenario.TestPaymentMethodId);
                return (StripeTestScenario.TestPaymentMethodId, null);
            }

            return (null, null);
        }
    }
}
