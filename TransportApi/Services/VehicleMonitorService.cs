using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using TransportApi.Models;

namespace TransportApi.Services
{
    public class VehicleStatusMonitorService : BackgroundService
    {
        private const int StatusRented = 2;
        private const int StatusNeedCheck = 3;
        private const int StatusInService = 4;

        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<VehicleStatusMonitorService> _logger;

        private readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(5);
        private readonly TimeSpan _idleTimeout = TimeSpan.FromDays(3);

        // Pojazdy, dla których utrata łączności została już zalogowana (pamięć procesu, bez zmian w bazie).
        private readonly HashSet<int> _lostDuringRide = new();

        private readonly LockConfirmationService _lockConfirmations;

        public VehicleStatusMonitorService(
            IServiceProvider serviceProvider,
            LockConfirmationService lockConfirmations,
            ILogger<VehicleStatusMonitorService> logger)
        {
            _serviceProvider = serviceProvider;
            _lockConfirmations = lockConfirmations;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Vehicle Status Monitor Service is starting.");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CheckAndClothVehiclesAsync();
                    await CheckLockConfirmationsAsync();
                    await UpdateVehiclesZoneStatusAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "An error occurred while checking vehicle statuses.");
                }

                try
                {
                    await Task.Delay(_checkInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _logger.LogInformation("Vehicle Status Monitor Service is stopping.");
        }

        private async Task CheckAndClothVehiclesAsync()
        {
            using (var scope = _serviceProvider.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var now = DateTime.UtcNow;
                var idleThreshold = now - _idleTimeout;
                var rideThreshold = now - RideConnection.OfflineTimeout;

                // 1. Pojazdy wolne: niski poziom baterii lub brak aktywności od 3 dni -> NeedCheck
                var idleVehicles = await dbContext.Vehicles
                    .Where(v => (v.Deleted == null || v.Deleted == false)
                             && v.VehicleStatusId != StatusNeedCheck
                             && v.VehicleStatusId != StatusRented
                             && v.VehicleStatusId != StatusInService
                             && (v.BatteryLevel < 15 || v.LastActivity < idleThreshold))
                    .ToListAsync();

                foreach (var vehicle in idleVehicles)
                {
                    _logger.LogWarning(
                        "Vehicle ID {Id} marked as NeedCheck. Reason: {Reason}, Battery = {Battery}%, LastActivity = {Activity}",
                        vehicle.Id,
                        vehicle.BatteryLevel < 15 ? "low battery" : "idle too long",
                        vehicle.BatteryLevel,
                        vehicle.LastActivity);

                    vehicle.VehicleStatusId = StatusNeedCheck;
                }

                if (idleVehicles.Count > 0)
                {
                    await dbContext.SaveChangesAsync();
                }

                // 2. Pojazdy w trakcie wypożyczenia bez telemetrii dłużej niż RideConnection.OfflineTimeout.
                // Status pozostaje Rented: wypożyczenie trwa, a po odzyskaniu łączności pojazd wznawia telemetrię.
                // Aplikacja widzi stan przez pole Vehicle.ConnectionLost, czas przerwy nie jest naliczany
                // (RentalPaymentService), a o NeedCheck decyduje zakończenie wypożyczenia (RentalController.EndRental).
                var silentIds = await dbContext.Vehicles
                    .Where(v => (v.Deleted == null || v.Deleted == false)
                             && v.VehicleStatusId == StatusRented
                             && v.LastActivity < rideThreshold
                             && dbContext.Rentals.Any(r => r.VehicleId == v.Id
                                                        && r.EndTime == null
                                                        && r.StartTime < rideThreshold))
                    .Select(v => v.Id)
                    .ToListAsync();

                foreach (var vehicleId in silentIds)
                {
                    if (_lostDuringRide.Add(vehicleId))
                    {
                        _logger.LogWarning(
                            "Vehicle ID {Id}: connection lost during ride (no telemetry for over {Seconds} s). Billing paused.",
                            vehicleId,
                            RideConnection.OfflineTimeout.TotalSeconds);
                    }
                }

                // Pojazdy, które znów przesyłają telemetrię albo których wypożyczenie się zakończyło
                foreach (var vehicleId in _lostDuringRide.Where(id => !silentIds.Contains(id)).ToList())
                {
                    _lostDuringRide.Remove(vehicleId);

                    var vehicle = await dbContext.Vehicles.AsNoTracking().FirstOrDefaultAsync(v => v.Id == vehicleId);
                    if (vehicle != null && vehicle.VehicleStatusId == StatusRented)
                    {
                        _logger.LogInformation(
                            "Vehicle ID {Id}: reconnected, telemetry resumed at {Activity}. Billing resumed.",
                            vehicleId,
                            vehicle.LastActivity);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Vehicle ID {Id}: rental ended while connection was lost.",
                            vehicleId);
                    }
                }
            }
        }

        // Pojazd jest odblokowany tylko w statusie "Rented" (wypożyczenie) lub "InService" (naprawa przez technika).
        // Pozostałe pojazdy powinny być zablokowane: sprawdzenie, czy urządzenie potwierdziło blokadę.
        private async Task CheckLockConfirmationsAsync()
        {
            using (var scope = _serviceProvider.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var notRentedIds = await dbContext.Vehicles
                    .Where(v => (v.Deleted == null || v.Deleted == false)
                             && v.VehicleStatusId != StatusRented
                             && v.VehicleStatusId != StatusInService)
                    .Select(v => v.Id)
                    .ToListAsync();

                _lockConfirmations.CheckPending(notRentedIds);
            }
        }

        private async Task UpdateVehiclesZoneStatusAsync()
        {
            using (var scope = _serviceProvider.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var vehicles = await dbContext.Vehicles.ToListAsync();
                var zones = await dbContext.Zones.ToListAsync();

                if (!vehicles.Any() || !zones.Any())
                {
                    return;
                }

                foreach (var vehicle in vehicles)
                {
                    var lastRoutePoint = await dbContext.RouteHistories
                        .Where(rh => rh.VehicleId == vehicle.Id)
                        .OrderByDescending(rh => rh.RecordedAt)
                        .FirstOrDefaultAsync();

                    if (lastRoutePoint == null)
                    {
                        continue;
                    }

                    double latitude = (double)lastRoutePoint.PositionX;
                    double longitude = (double)lastRoutePoint.PositionY;

                    bool isInZone = false;

                    var matchingZones = zones
                        .Where(z => z.VehicleTypeId == vehicle.VehicleTypeId)
                        .ToList();

                    foreach (var zone in matchingZones)
                    {
                        if (string.IsNullOrWhiteSpace(zone.Coordinates))
                            continue;

                        try
                        {
                            var polygon = CreatePolygon(zone.Coordinates);
                            var point = new Point(longitude, latitude);

                            if (polygon.Contains(point) || polygon.Touches(point))
                            {
                                isInZone = true;
                                break;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(
                                ex,
                                "Error processing zone {ZoneId} coordinates for vehicle {VehicleId}.",
                                zone.Id,
                                vehicle.Id);
                        }
                    }

                    if (vehicle.In_Zone != isInZone)
                    {
                        _logger.LogInformation(
                            "Vehicle {VehicleId}: In_zone changed from {OldStatus} to {NewStatus}. Coordinates: {Lat}, {Lon}",
                            vehicle.Id,
                            vehicle.In_Zone,
                            isInZone,
                            latitude,
                            longitude);

                        vehicle.In_Zone = isInZone;
                    }
                }

                await dbContext.SaveChangesAsync();
            }
        }

        private Polygon CreatePolygon(string coordinates)
        {
            var points = coordinates
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair =>
                {
                    var parts = pair.Split(',', StringSplitOptions.RemoveEmptyEntries);

                    if (parts.Length != 2)
                        throw new FormatException($"Invalid coordinate: {pair}");

                    double latitude = double.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
                    double longitude = double.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);

                    return new Coordinate(longitude, latitude);
                })
                .ToList();

            if (points.Count < 3)
            {
                throw new FormatException("A zone must contain at least 3 coordinates.");
            }

            if (!points.First().Equals2D(points.Last()))
            {
                points.Add(points.First());
            }

            return GeometryFactory.Default.CreatePolygon(points.ToArray());
        }
    }
}