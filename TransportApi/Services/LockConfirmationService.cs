using TransportApi.Dto;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace TransportApi.Services
{
    // Potwierdzanie poleceń blokady (bez zmian w bazie, stan w pamięci serwera).
    //  - Pojazd w każdej telemetrii podaje swój stan blokady (TelemetryDto.Locked).
    //  - Pojazd jest odblokowany w statusie "Rented" (wypożyczenie) i "InService" (tryb serwisowy technika).
    //  - Gdy status pojazdu w bazie przestaje być jednym z nich, a pojazd ostatnio zgłaszał "odblokowany",
    //    blokada czeka na potwierdzenie (VehicleStatusMonitorService.CheckLockConfirmations).
    //  - Telemetria z Locked = true potwierdza blokadę; brak potwierdzenia przez ConfirmTimeout -> ostrzeżenie w logu.
    public class LockConfirmationService
    {
        public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(30);

        private readonly ILogger<LockConfirmationService> _logger;

        // Ostatni stan zgłoszony przez pojazd: true = zablokowany
        private readonly ConcurrentDictionary<int, bool> _reportedLocked = new();

        // Blokady oczekujące na potwierdzenie: od kiedy czekają
        private readonly ConcurrentDictionary<int, DateTime> _pendingSince = new();

        // Blokady, dla których ostrzeżenie o braku potwierdzenia zostało już zalogowane
        private readonly ConcurrentDictionary<int, bool> _warned = new();

        public LockConfirmationService(ILogger<LockConfirmationService> logger)
        {
            _logger = logger;
        }

        // Wywoływane przy każdej poprawnie podpisanej telemetrii
        public void ReportState(int vehicleId, bool locked)
        {
            _reportedLocked[vehicleId] = locked;

            if (!locked) return;

            if (_pendingSince.TryRemove(vehicleId, out var since))
            {
                _warned.TryRemove(vehicleId, out _);
                _logger.LogInformation(
                    "Vehicle ID {Id}: lock confirmed by the device after {Seconds:F0} s.",
                    vehicleId, (DateTime.UtcNow - since).TotalSeconds);
            }
            else
            {
                _logger.LogInformation("Vehicle ID {Id}: device reports locked state.", vehicleId);
            }
        }

        // Wywoływane cyklicznie z listą pojazdów, które powinny być zablokowane (status inny niż Rented i InService)
        public void CheckPending(IEnumerable<int> notRentedVehicleIds)
        {
            var now = DateTime.UtcNow;
            var shouldBeLocked = new HashSet<int>(notRentedVehicleIds);

            // Pojazd znów jest w statusie Rented / InService (odblokowany zgodnie z zasadami):
            // usuwamy stare „oczekiwanie na potwierdzenie”, żeby po kolejnym zwrocie liczyć 30 s od nowa,
            // a nie od chwili sprzed wypożyczenia (inaczej ostrzeżenie pojawiało się od razu).
            foreach (var id in _pendingSince.Keys)
            {
                if (!shouldBeLocked.Contains(id))
                {
                    _pendingSince.TryRemove(id, out _);
                    _warned.TryRemove(id, out _);
                }
            }

            foreach (var id in shouldBeLocked)
            {
                // Pojazd ostatnio zgłosił "odblokowany", a powinien być zablokowany
                if (!_reportedLocked.TryGetValue(id, out var locked) || locked)
                {
                    continue;
                }

                if (_pendingSince.TryAdd(id, now))
                {
                    _logger.LogInformation("Vehicle ID {Id}: lock command issued, waiting for confirmation.", id);
                    continue;
                }

                var since = _pendingSince[id];
                if (now - since > ConfirmTimeout && _warned.TryAdd(id, true))
                {
                    _logger.LogWarning(
                        "Vehicle ID {Id}: lock NOT confirmed for {Seconds} s. The vehicle may still be unlocked.",
                        id, ConfirmTimeout.TotalSeconds);
                }
            }
        }
    }
}
