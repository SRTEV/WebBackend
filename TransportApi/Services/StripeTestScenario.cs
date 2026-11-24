namespace TransportApi.Services
{
    // Jednoznacznie wydzielony scenariusz testowy Stripe.
    // Testowa metoda płatności "pm_card_visa" może zostać użyta WYŁĄCZNIE gdy jednocześnie:
    //  1) aplikacja działa w środowisku Development (ASPNETCORE_ENVIRONMENT=Development),
    //  2) w konfiguracji włączono flagę PaymentTesting:UseStripeTestPaymentMethod = true,
    //  3) skonfigurowany klucz Stripe jest kluczem testowym (sk_test_...).
    // W każdym innym przypadku brak prawidłowej metody płatności użytkownika kończy się komunikatem o błędzie.
    public static class StripeTestScenario
    {
        public const string TestPaymentMethodId = "pm_card_visa";
        public const string ConfigKey = "PaymentTesting:UseStripeTestPaymentMethod";

        public static bool IsEnabled(IHostEnvironment environment, IConfiguration configuration) =>
            environment.IsDevelopment()
            && configuration.GetValue<bool>(ConfigKey)
            && (configuration["STRIPE"]?.StartsWith("sk_test_", StringComparison.Ordinal) ?? false);
    }
}
