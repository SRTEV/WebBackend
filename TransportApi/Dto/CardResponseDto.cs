using TransportApi.Models;

namespace TransportApi.Dto;

// Karta zwracana przez API: tylko ostatnie 4 cyfry i data ważności (bez tokenów Stripe).
public class CardResponseDto
{
    public int Id { get; set; }

    public string? CardLast4 { get; set; }

    // Numer zamaskowany do wyświetlenia, np. „•••• •••• •••• 4242”
    public string? MaskedNumber { get; set; }

    public DateOnly? ExpiryDate { get; set; }

    public static CardResponseDto FromCard(Card card) => new CardResponseDto
    {
        Id = card.Id,
        CardLast4 = card.CardLast4,
        MaskedNumber = string.IsNullOrEmpty(card.CardLast4) ? null : $"•••• •••• •••• {card.CardLast4}",
        ExpiryDate = card.ExpiryDate
    };
}
