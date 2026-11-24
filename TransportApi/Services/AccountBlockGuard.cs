using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TransportApi.Models;

namespace TransportApi.Services
{
    // Wspólna kontrola blokady konta po stronie serwera.
    // Używana przy logowaniu oraz przed działaniami wrażliwymi (rozpoczęcie wypożyczenia,
    // dodanie / zmiana karty płatniczej), ponieważ wydany token JWT jest ważny 5 dni
    // i sama kontrola przy logowaniu nie wystarcza po zablokowaniu aktywnego użytkownika.
    public static class AccountBlockGuard
    {
        public const string ErrorCode = "account_blocked";

        public static bool IsBlocked(User user) => user.IsBlocked == true;

        // Odpowiedź 403 Forbidden z komunikatem i powodem blokady podanym przez administratora.
        public static ObjectResult BlockedResult(User user) =>
            new ObjectResult(new
            {
                message = "This user account is blocked.",
                errorCode = ErrorCode,
                blockedReason = user.BlockedReason
            })
            { StatusCode = StatusCodes.Status403Forbidden };
    }
}
