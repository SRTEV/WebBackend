using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TransportApi.Models;

public partial class Card
{
    public int Id { get; set; }

    // PCI DSS: pełny numer karty (PAN) nie jest przechowywany.
    // Zapisujemy tylko ostatnie 4 cyfry (do wyświetlenia w aplikacji) — pobrane ze Stripe, nie od klienta.
    public string? CardLast4 { get; set; }

    public DateOnly? ExpiryDate { get; set; }

    // Odcisk karty (fingerprint) ze Stripe — pozwala rozpoznać tę samą kartę („karta rodzinna”) bez numeru karty.
    [JsonIgnore]
    public string? CardFingerprint { get; set; }

    // PCI DSS 3.3.1: kod CVV/CVC nie jest przechowywany (ani jawnie, ani zaszyfrowany/zhashowany).
    // Zamiast niego zapisywane są wyłącznie tokeny Stripe (klient + metoda płatności).
    // Tokeny nie są zwracane w odpowiedziach API.
    [JsonIgnore]
    public string? StripeCustomerId { get; set; }

    [JsonIgnore]
    public string? StripePaymentMethodId { get; set; }

    [JsonIgnore]
    public virtual ICollection<User> Users { get; set; } = new List<User>();
}
