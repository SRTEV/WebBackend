using System;
using System.Collections.Generic;
using System.Linq;
using TransportApi.Models;

namespace TransportApi.Services
{
    public enum RewardKind
    {
        None,
        FreeKm,    // Unit = liczba darmowych kilometrów
        Discount,  // Unit = rabat w procentach
        FreeRide   // Unit = ID planu taryfowego (Rental_Plan.ID), na którym przejazd jest darmowy
    }

    // Zasady nagród za wyzwania w jednym miejscu (bez zmian w bazie danych).
    // Nagrody wyzwania (Reward_type) są uporządkowane wg ID:
    //   1. nagroda -> 1. miejsce, 2. nagroda -> miejsca 2–4, 3. nagroda -> 5. miejsce.
    // Używane przez: CompetitionFinalizerBackgroundService, RentalPaymentService, CompetitionController, UsersResultController.
    public static class CompetitionRewards
    {
        public const string GoalMarathon = "Marathon";       // wynik = suma dystansów (m)
        public const string GoalExpedition = "Expedition";   // wynik = najdłuższy przejazd (m)

        public static readonly string[] AllowedGoals = { GoalMarathon, GoalExpedition };

        // Nazwa celu musi być dokładnie "Marathon" albo "Expedition" (bez sufiksów).
        public static string? GoalKind(string? goalName)
        {
            if (string.IsNullOrWhiteSpace(goalName)) return null;
            var name = goalName.Trim();
            return AllowedGoals.FirstOrDefault(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsMarathon(string? goalName) => GoalKind(goalName) == GoalMarathon;
        public static bool IsExpedition(string? goalName) => GoalKind(goalName) == GoalExpedition;

        public static RewardKind KindOf(string? rewardName)
        {
            // Nazwa nagrody musi być dokładnie "free km", "discount" albo "free ride" (bez sufiksów).
            var n = rewardName?.Trim().ToLowerInvariant() ?? string.Empty;
            if (n == "free km") return RewardKind.FreeKm;
            if (n == "discount") return RewardKind.Discount;
            if (n == "free ride") return RewardKind.FreeRide;
            return RewardKind.None;
        }

        // Indeks nagrody (wg kolejności ID) dla miejsca; null = brak nagrody.
        public static int? RewardIndexForRank(int? rank)
        {
            if (rank == null || rank < 1) return null;
            if (rank == 1) return 0;
            if (rank <= 4) return 1;
            if (rank == 5) return 2;
            return null;
        }

        public static RewardType? RewardForRank(IEnumerable<RewardType> competitionRewards, int? rank)
        {
            var index = RewardIndexForRank(rank);
            if (index == null) return null;
            return competitionRewards.OrderBy(r => r.Id).ElementAtOrDefault(index.Value);
        }

        // Wartość zapisywana w Users_result.Reward_amount po zakończeniu wyzwania (> 0 = nagroda do wykorzystania).
        //  - free km:   liczba km z Unit
        //  - discount:  procent z Unit (maks. 100)
        //  - free ride: 1 (jeden darmowy przejazd; plan taryfowy jest w Unit, a nie w Reward_amount)
        public static int InitialAmount(RewardType? reward)
        {
            if (reward == null) return 0;
            switch (KindOf(reward.Name))
            {
                case RewardKind.FreeKm:
                    return int.TryParse(reward.Unit, out var km) && km > 0 ? km : 0;
                case RewardKind.Discount:
                    return int.TryParse(reward.Unit, out var pct) && pct > 0 ? Math.Min(pct, 100) : 0;
                case RewardKind.FreeRide:
                    return int.TryParse(reward.Unit, out var planId) && planId > 0 ? 1 : 0;
                default:
                    return 0;
            }
        }

        // Miejsca „1, 1, 3”: równy wynik = to samo miejsce (i ta sama nagroda).
        // Zwraca słownik: Users_result.ID -> miejsce.
        public static Dictionary<int, int> ComputeRanks(IEnumerable<(int Id, int Score)> results)
        {
            var ordered = results.OrderByDescending(r => r.Score).ThenBy(r => r.Id).ToList();
            var ranks = new Dictionary<int, int>();
            for (int i = 0; i < ordered.Count; i++)
            {
                ranks[ordered[i].Id] = (i > 0 && ordered[i].Score == ordered[i - 1].Score)
                    ? ranks[ordered[i - 1].Id]
                    : i + 1;
            }
            return ranks;
        }
    }
}
