using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Stripe;
using TransportApi.Services;

namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class CardController : ControllerBase
    {
        private const string CardDataMismatchMessage =
            "Card already exists in the database, but different data (expiry date or card) is provided.";

        private readonly AppDbContext _context;
        private readonly ILogger<CardController> _logger;

        public CardController(AppDbContext context, IConfiguration configuration, ILogger<CardController> logger)
        {
            _context = context;
            _logger = logger;

            StripeConfiguration.ApiKey = configuration["STRIPE"];
        }

        // Lista kart tylko dla administratora; zwracane są wyłącznie ostatnie 4 cyfry
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<IEnumerable<CardResponseDto>>> GetCards()
        {
            var cards = await _context.Cards.ToListAsync();
            return Ok(cards.Select(CardResponseDto.FromCard));
        }

        [HttpGet("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<CardResponseDto>> GetCard(int id)
        {
            var card = await _context.Cards.FindAsync(id);
            if (card == null) return NotFound();
            return Ok(CardResponseDto.FromCard(card));
        }

        // POST: api/card
        // Przyjmuje datę ważności i token Stripe (paymentMethodId). Pełny numer karty i CVV nie są przyjmowane ani zapisywane:
        // w bazie zostają tylko ostatnie 4 cyfry i odcisk karty (fingerprint) ze Stripe.
        [HttpPost]
        [Authorize]
        public async Task<ActionResult<TransportApi.Models.Card>> PostCard(CardRequestDto card)
        {
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (userIdClaim == null) return Unauthorized();

            int userId = int.Parse(userIdClaim);
            var user = await _context.Users
                .Include(u => u.Card)
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user == null) return NotFound("User not found");
            if (AccountBlockGuard.IsBlocked(user)) return AccountBlockGuard.BlockedResult(user);

            var (paymentMethod, validationError) = await ValidateCardRequestAsync(card);
            if (validationError != null) return BadRequest(new { message = validationError });

            // 1. Шукаємо, чи є вже така картка в базі — за відбитком картки (fingerprint) у Stripe, а не за номером
            var existingCardInDb = await FindCardByFingerprintAsync(paymentMethod!);

            if (existingCardInDb != null && existingCardInDb.Id != user.CardId)
            {
                // Перевіряємо валідність реквізитів (термін дії + відбиток картки у Stripe замість CVV)
                var familyError = await VerifyFamilyCardAsync(existingCardInDb, card, paymentMethod!, user.Email);
                if (familyError != null) return BadRequest(new { message = familyError });

                // Якщо дані повністю збігаються (сімейна картка) — просто прив'язуємо її до юзера
                user.CardId = existingCardInDb.Id;
                _context.Users.Update(user);
                await _context.SaveChangesAsync();

                return Ok(CardResponseDto.FromCard(existingCardInDb));
            }

            // 2. Якщо картки немає в базі (або це та сама картка користувача), а у юзера ВЖЕ є своя прив'язана картка — оновлюємо її
            if (user.Card != null)
            {
                var stripeError = await SaveVerifiedPaymentMethodAsync(user.Card, paymentMethod!, user.Email);
                if (stripeError != null) return BadRequest(new { message = stripeError });

                user.Card.ExpiryDate = card.ExpiryDate;

                _context.Cards.Update(user.Card);
                await _context.SaveChangesAsync();
                return Ok(CardResponseDto.FromCard(user.Card));
            }
            else
            {
                // 3. Якщо картки немає ні в базі, ні у користувача — створюємо повністю нову
                var newCard = new TransportApi.Models.Card
                {
                    ExpiryDate = card.ExpiryDate
                };

                var stripeError = await SaveVerifiedPaymentMethodAsync(newCard, paymentMethod!, user.Email);
                if (stripeError != null) return BadRequest(new { message = stripeError });

                _context.Cards.Add(newCard);
                await _context.SaveChangesAsync();

                user.CardId = newCard.Id;
                _context.Users.Update(user);
                await _context.SaveChangesAsync();

                return Ok(CardResponseDto.FromCard(newCard));
            }
        }

        // DELETE: api/card/delete/{id}
        [HttpDelete("delete/{id}")]
        [Authorize]
        public async Task<IActionResult> DeleteCard(int id)
        {
            var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdClaim == null) return Unauthorized();

            int userId = int.Parse(userIdClaim);
            var user = await _context.Users.FindAsync(userId);
            if (user == null) return NotFound("User not found");

            if (user.CardId != id) return Forbid();


            user.CardId = null;
            _context.Users.Update(user);


            var otherUsersUsingCard = await _context.Users
                .AnyAsync(u => u.CardId == id && u.Id != userId);

            var card = await _context.Cards.FindAsync(id);
            if (card != null && !otherUsersUsingCard)
            {
                await DeleteStripeCustomerAsync(card);
                _context.Cards.Remove(card);
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = "Card deleted successfully" });
        }


        [HttpPut("{id}")]
        [Authorize]
        public async Task<IActionResult> UpdateCard(int id, CardRequestDto updatedCard)
        {
            var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdClaim == null) return Unauthorized();

            int userId = int.Parse(userIdClaim);
            var user = await _context.Users
                .Include(u => u.Card)
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user == null) return NotFound("User not found");
            if (AccountBlockGuard.IsBlocked(user)) return AccountBlockGuard.BlockedResult(user);

            var (paymentMethod, validationError) = await ValidateCardRequestAsync(updatedCard);
            if (validationError != null) return BadRequest(new { message = validationError });

            // Зберігаємо ID поточної картки користувача до зміни
            int? oldCardId = user.CardId;

            // 1. Перевіряємо, чи ця картка (за fingerprint у Stripe) вже існує в базі в когось іншого (сімейна картка)
            var existingCardInDb = await FindCardByFingerprintAsync(paymentMethod!);

            if (existingCardInDb != null && existingCardInDb.Id != user.CardId)
            {
                // Якщо картка існує в іншого юзера, але дані відрізняються — забороняємо
                var familyError = await VerifyFamilyCardAsync(existingCardInDb, updatedCard, paymentMethod!, user.Email);
                if (familyError != null) return BadRequest(new { message = familyError });

                // Приєднуємося до існуючої сімейної картки
                user.CardId = existingCardInDb.Id;
                _context.Users.Update(user);

                // Перевіряємо стару картку: чи використовував її хтось інший, окрім нас
                if (oldCardId.HasValue)
                {
                    var otherUsersUsingOldCard = await _context.Users
                        .AnyAsync(u => u.CardId == oldCardId.Value && u.Id != userId);

                    // Якщо ми були єдиним власником старої картки — видаляємо її з бази назавжди!
                    if (!otherUsersUsingOldCard)
                    {
                        var oldCard = await _context.Cards.FindAsync(oldCardId.Value);
                        if (oldCard != null)
                        {
                            await DeleteStripeCustomerAsync(oldCard);
                            _context.Cards.Remove(oldCard);
                        }
                    }
                }

                await _context.SaveChangesAsync();
                return Ok(CardResponseDto.FromCard(existingCardInDb));
            }

            // 2. Якщо це оновлення на абсолютно нову картку (або зміна власних реквізитів)
            if (user.Card != null)
            {
                var currentCardId = user.Card.Id;

                // Перевіряємо, чи використовує поточну картку хтось інший (чи є вона сімейною)
                var otherUsersUsingCard = await _context.Users
                    .AnyAsync(u => u.CardId == currentCardId && u.Id != userId);

                if (otherUsersUsingCard)
                {
                    // Якщо картка спільна, не чіпаємо її дані для інших учасників, а лише відв'язуємо поточного юзера
                    var newPersonalCard = new TransportApi.Models.Card
                    {
                        ExpiryDate = updatedCard.ExpiryDate
                    };

                    var stripeError = await SaveVerifiedPaymentMethodAsync(newPersonalCard, paymentMethod!, user.Email);
                    if (stripeError != null) return BadRequest(new { message = stripeError });

                    user.CardId = null;
                    _context.Users.Update(user);
                    await _context.SaveChangesAsync();

                    // Створюємо нову персональну картку для цього юзера
                    _context.Cards.Add(newPersonalCard);
                    await _context.SaveChangesAsync();

                    user.CardId = newPersonalCard.Id;
                    _context.Users.Update(user);
                    await _context.SaveChangesAsync();

                    return Ok(CardResponseDto.FromCard(newPersonalCard));
                }
                else
                {
                    // Якщо картка належала ТІЛЬКИ нам (не сімейна) — просто оновлюємо її реквізити на місці
                    var stripeError = await SaveVerifiedPaymentMethodAsync(user.Card, paymentMethod!, user.Email);
                    if (stripeError != null) return BadRequest(new { message = stripeError });

                    user.Card.ExpiryDate = updatedCard.ExpiryDate;

                    _context.Cards.Update(user.Card);
                    await _context.SaveChangesAsync();
                    return Ok(CardResponseDto.FromCard(user.Card));
                }
            }
            else
            {
                // Якщо у користувача взагалі не було картки — створюємо нову
                var newCard = new TransportApi.Models.Card
                {
                    ExpiryDate = updatedCard.ExpiryDate
                };

                var stripeError = await SaveVerifiedPaymentMethodAsync(newCard, paymentMethod!, user.Email);
                if (stripeError != null) return BadRequest(new { message = stripeError });

                _context.Cards.Add(newCard);
                await _context.SaveChangesAsync();

                user.CardId = newCard.Id;
                _context.Users.Update(user);
                await _context.SaveChangesAsync();

                return Ok(CardResponseDto.FromCard(newCard));
            }
        }

        // GET: api/card/user-card — karta zalogowanego użytkownika.
        // Użytkownik jest brany z tokenu JWT; userId w adresie (dla zgodności ze starą wersją aplikacji) jest ignorowany.
        [HttpGet("user-card/{userId?}")]
        [Authorize]
        public async Task<ActionResult<CardResponseDto>> GetUserCard(int? userId)
        {
            var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!int.TryParse(userIdClaim, out int currentUserId)) return Unauthorized();

            var user = await _context.Users
                .Include(u => u.Card)
                .FirstOrDefaultAsync(u => u.Id == currentUserId);

            if (user == null) return NotFound(new { message = "User not found" });
            if (user.Card == null) return NotFound(new { message = "User has no card" });

            return Ok(CardResponseDto.FromCard(user.Card));
        }

        // ===================== Stripe (tokenizacja karty) =====================

        // Sprawdza dane z żądania i pobiera z Stripe metodę płatności utworzoną przez aplikację.
        // Zwraca komunikat błędu, jeśli dane są niepoprawne.
        private async Task<(PaymentMethod? PaymentMethod, string? Error)> ValidateCardRequestAsync(CardRequestDto card)
        {
            if (card.ExpiryDate == null)
            {
                return (null, "Card expiry date is required.");
            }

            if (string.IsNullOrWhiteSpace(card.PaymentMethodId) || !card.PaymentMethodId.StartsWith("pm_"))
            {
                return (null, "A valid payment method is required. The card could not be verified by the payment provider.");
            }

            PaymentMethod paymentMethod;
            try
            {
                paymentMethod = await new PaymentMethodService().GetAsync(card.PaymentMethodId);
            }
            catch (StripeException ex)
            {
                _logger.LogWarning("Stripe payment method lookup failed: {StripeErrorCode}", ex.StripeError?.Code);
                return (null, "The provided payment method is invalid.");
            }

            // Token musi odpowiadać karcie podanej przez użytkownika (data ważności) i mieć odcisk karty
            if (paymentMethod.Card == null
                || string.IsNullOrEmpty(paymentMethod.Card.Fingerprint)
                || paymentMethod.Card.ExpMonth != card.ExpiryDate.Value.Month
                || paymentMethod.Card.ExpYear != card.ExpiryDate.Value.Year)
            {
                return (null, "The payment method does not match the provided card data.");
            }

            return (paymentMethod, null);
        }

        // Szuka karty w bazie po odcisku karty (fingerprint) ze Stripe — zamiast po pełnym numerze, którego już nie przechowujemy.
        // Karty dodane przed tą zmianą (z tokenem, ale bez zapisanego odcisku) są uzupełniane przy pierwszym dopasowaniu.
        private async Task<TransportApi.Models.Card?> FindCardByFingerprintAsync(PaymentMethod paymentMethod)
        {
            var fingerprint = paymentMethod.Card?.Fingerprint;
            if (string.IsNullOrEmpty(fingerprint)) return null;

            var card = await _context.Cards.FirstOrDefaultAsync(c => c.CardFingerprint == fingerprint);
            if (card != null) return card;

            var last4 = paymentMethod.Card!.Last4;
            var legacyCards = await _context.Cards
                .Where(c => c.CardFingerprint == null && c.StripePaymentMethodId != null && c.CardLast4 == last4)
                .ToListAsync();

            foreach (var legacyCard in legacyCards)
            {
                try
                {
                    var legacyPaymentMethod = await new PaymentMethodService().GetAsync(legacyCard.StripePaymentMethodId);
                    legacyCard.CardFingerprint = legacyPaymentMethod.Card?.Fingerprint;
                    if (legacyCard.CardFingerprint == fingerprint)
                    {
                        await _context.SaveChangesAsync();
                        return legacyCard;
                    }
                }
                catch (StripeException ex)
                {
                    _logger.LogWarning("Stripe payment method lookup failed: {StripeErrorCode}", ex.StripeError?.Code);
                }
            }

            await _context.SaveChangesAsync();
            return null;
        }

        // Karta „rodzinna”: karta jest już znaleziona po tym samym odcisku (fingerprint) ze Stripe,
        // więc porównujemy jeszcze datę ważności, a nową metodę płatności weryfikujemy u wystawcy karty (SetupIntent sprawdza m.in. CVC).
        private async Task<string?> VerifyFamilyCardAsync(TransportApi.Models.Card existingCard, CardRequestDto request,
            PaymentMethod newPaymentMethod, string? email)
        {
            if (existingCard.ExpiryDate != request.ExpiryDate)
            {
                return CardDataMismatchMessage;
            }

            // Weryfikacja nowej metody płatności u wystawcy karty (bez zapisywania jej)
            try
            {
                var setupIntent = await new SetupIntentService().CreateAsync(new SetupIntentCreateOptions
                {
                    PaymentMethod = newPaymentMethod.Id,
                    Confirm = true,
                    AutomaticPaymentMethods = new SetupIntentAutomaticPaymentMethodsOptions
                    {
                        Enabled = true,
                        AllowRedirects = "never"
                    }
                });

                return setupIntent.Status == "succeeded"
                    ? null
                    : "The card could not be verified by the payment provider.";
            }
            catch (StripeException ex)
            {
                _logger.LogWarning("Stripe card verification failed: {StripeErrorCode}", ex.StripeError?.Code);
                return ex.StripeError?.Message ?? "The card could not be verified by the payment provider.";
            }
        }

        // Weryfikuje kartę w Stripe (SetupIntent), przypina metodę płatności do klienta Stripe
        // i zapisuje w encji WYŁĄCZNIE tokeny (cus_..., pm_...). Zwraca komunikat błędu albo null.
        private async Task<string?> SaveVerifiedPaymentMethodAsync(TransportApi.Models.Card card, PaymentMethod paymentMethod, string? email)
        {
            var paymentMethodId = paymentMethod.Id;
            try
            {
                var customerId = card.StripeCustomerId;
                if (string.IsNullOrEmpty(customerId))
                {
                    var customer = await new CustomerService().CreateAsync(new CustomerCreateOptions { Email = email });
                    customerId = customer.Id;
                }

                var setupIntent = await new SetupIntentService().CreateAsync(new SetupIntentCreateOptions
                {
                    Customer = customerId,
                    PaymentMethod = paymentMethodId,
                    Confirm = true,
                    Usage = "off_session",
                    AutomaticPaymentMethods = new SetupIntentAutomaticPaymentMethodsOptions
                    {
                        Enabled = true,
                        AllowRedirects = "never"
                    }
                });

                if (setupIntent.Status != "succeeded")
                {
                    return "The card could not be verified by the payment provider.";
                }

                var previousPaymentMethodId = card.StripePaymentMethodId;
                card.StripeCustomerId = customerId;
                card.StripePaymentMethodId = paymentMethodId;
                // Zamiast pełnego numeru karty zapisujemy tylko ostatnie 4 cyfry i odcisk karty ze Stripe
                card.CardLast4 = paymentMethod.Card?.Last4;
                card.CardFingerprint = paymentMethod.Card?.Fingerprint;

                if (!string.IsNullOrEmpty(previousPaymentMethodId) && previousPaymentMethodId != paymentMethodId)
                {
                    try
                    {
                        await new PaymentMethodService().DetachAsync(previousPaymentMethodId);
                    }
                    catch (StripeException ex)
                    {
                        _logger.LogWarning("Could not detach previous Stripe payment method: {StripeErrorCode}", ex.StripeError?.Code);
                    }
                }

                return null;
            }
            catch (StripeException ex)
            {
                _logger.LogWarning("Stripe card verification failed: {StripeErrorCode}", ex.StripeError?.Code);
                return ex.StripeError?.Message ?? "The card could not be verified by the payment provider.";
            }
        }

        // Po usunięciu karty usuwamy też klienta Stripe (Stripe odpina wtedy jego metody płatności).
        private async Task DeleteStripeCustomerAsync(TransportApi.Models.Card card)
        {
            if (string.IsNullOrEmpty(card.StripeCustomerId)) return;

            try
            {
                await new CustomerService().DeleteAsync(card.StripeCustomerId);
            }
            catch (StripeException ex)
            {
                _logger.LogWarning("Could not delete Stripe customer: {StripeErrorCode}", ex.StripeError?.Code);
            }
        }
    }
}
