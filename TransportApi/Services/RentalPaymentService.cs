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
                .Where(rh => rh.RentalId == rental.Id)
                .Select(rh => rh.RecordedAt)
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

            // ===== Nagrody z wyzwań (zasady w CompetitionRewards) =====
            // Najstarsza niewykorzystana nagroda użytkownika: Reward_amount > 0 i brak PaymentID.
            var userResult = await _context.UsersResults
                .AsNoTracking()
                .Where(ur => ur.UserId == user.Id && ur.PaymentId == null && ur.RewardAmount > 0)
                .OrderBy(ur => ur.Id)
                .FirstOrDefaultAsync();

            bool isCoveredByReward = false;

            if (userResult != null)
            {
                var rewards = await _context.RewardTypes
                    .AsNoTracking()
                    .Where(rt => rt.CompetitionId == userResult.CompetitionId)
                    .ToListAsync();

                var matchedReward = CompetitionRewards.RewardForRank(rewards, userResult.Rank);
                decimal amountWithReward = amount;
                bool rewardApplies = false;

                switch (CompetitionRewards.KindOf(matchedReward?.Name))
                {
                    case RewardKind.FreeKm:
                    {
                        decimal freeKmAvailable = userResult.RewardAmount;
                        decimal tripDistanceKm = rental.Distance > 0 ? (decimal)rental.Distance / 1000m : (totalMinutes / 5m);

                        if (tripDistanceKm <= freeKmAvailable)
                        {
                            amountWithReward = 0;
                        }
                        else
                        {
                            decimal pricePerKm = tripDistanceKm > 0 ? originalAmount / tripDistanceKm : originalAmount;
                            amountWithReward = originalAmount - freeKmAvailable * pricePerKm;
                        }
                        rewardApplies = true;
                        break;
                    }
                    case RewardKind.Discount:
                    {
                        decimal discountPercent = Math.Min(userResult.RewardAmount, 100);
                        amountWithReward = amount - (amount * discountPercent / 100);
                        rewardApplies = true;
                        break;
                    }
                    case RewardKind.FreeRide:
                    {
                        // Unit = ID planu taryfowego: przejazd na tym planie jest w całości darmowy.
                        if (int.TryParse(matchedReward!.Unit, out int rewardPlanId) && rental.RentalPlanId == rewardPlanId)
                        {
                            amountWithReward = 0;
                            rewardApplies = true;
                        }
                        break;
                    }
                }

                if (rewardApplies)
                {
                    // Atomowe „zajęcie” nagrody: przy dwóch równoczesnych rozliczeniach wykorzysta ją tylko jedno.
                    var claimed = await _context.UsersResults
                        .Where(ur => ur.Id == userResult.Id && ur.PaymentId == null && ur.RewardAmount > 0)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(ur => ur.RewardAmount, 0));

                    if (claimed == 1)
                    {
                        amount = amountWithReward;
                        isCoveredByReward = true;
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
            else
            {
                // Kwota po nagrodzie: zaokrąglenie do groszy (Stripe pobiera kwotę w groszach).
                amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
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
                // Nagroda (jeśli była) zostaje wykorzystana, więc dług = kwota PO nagrodzie, a nie pełna cena.
                user.OustandingBalances += amount;
                _context.Users.Update(user);
            }

            await _context.SaveChangesAsync();

            if (userResult != null && isCoveredByReward)
            {
                // Powiązanie nagrody z płatnością (zmieniamy tylko PaymentID).
                await _context.UsersResults
                    .Where(ur => ur.Id == userResult.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(ur => ur.PaymentId, (int?)payment.Id));
            }

            if (paymentStatus == "Failed")
            {
                return new RentalPaymentResult
                {
                    Status = paymentStatus,
                    Amount = amount,
                    CalculatedAmount = amount,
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
