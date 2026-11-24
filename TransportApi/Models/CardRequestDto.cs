namespace TransportApi.Models;

// Dane karty przyjmowane przez API przy dodawaniu/zmianie karty.
// Celowo NIE ma tu pola CVV/CVC ani pełnego numeru karty: dane karty są używane wyłącznie w aplikacji mobilnej,
// w pamięci, do utworzenia metody płatności w Stripe (tokenizacja), i nigdy nie trafiają na serwer.
// Ostatnie 4 cyfry i odcisk karty serwer pobiera ze Stripe na podstawie PaymentMethodId.
public class CardRequestDto
{
    public DateOnly? ExpiryDate { get; set; }

    // Identyfikator metody płatności Stripe (pm_...) utworzony po stronie klienta.
    public string? PaymentMethodId { get; set; }
}
