using System;
using System.Collections.Generic;
using System.Linq;

namespace TransportApi.Services
{
    // Wspólne reguły dotyczące utraty łączności z pojazdem w trakcie wypożyczenia.
    // Nie wymaga zmian w bazie: stan liczony jest z Vehicle.LastActivity i punktów Route_History.
    public static class RideConnection
    {
        // Czas bez telemetrii, po którym uznaje się, że łączność z pojazdem została utracona.
        public static readonly TimeSpan OfflineTimeout = TimeSpan.FromMinutes(1);

        public static bool IsSilent(DateTime? lastActivity, DateTime nowUtc)
            => lastActivity == null || lastActivity.Value < nowUtc - OfflineTimeout;

        // Łączny czas przerw w telemetrii dłuższych niż OfflineTimeout.
        // Oś czasu: StartTime -> kolejne punkty Route_History -> EndTime.
        // Za ten czas użytkownik nie płaci (przerwa wynika z braku łączności, a nie z jazdy).
        public static TimeSpan GetPausedTime(DateTime start, DateTime end, IEnumerable<DateTime> pointTimes)
        {
            var timeline = new List<DateTime> { start };
            timeline.AddRange(pointTimes.Where(t => t > start && t < end).OrderBy(t => t));
            timeline.Add(end);

            var paused = TimeSpan.Zero;
            for (int i = 0; i < timeline.Count - 1; i++)
            {
                var gap = timeline[i + 1] - timeline[i];
                if (gap > OfflineTimeout)
                {
                    paused += gap;
                }
            }

            return paused;
        }
    }
}
