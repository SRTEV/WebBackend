using System;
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
        private readonly TimeSpan _rideOfflineTimeout = TimeSpan.FromMinutes(1);

        public VehicleStatusMonitorService(
            IServiceProvider serviceProvider,
            ILogger<VehicleStatusMonitorService> logger)
        {
            _serviceProvider = serviceProvider;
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
                var rideThreshold = now - _rideOfflineTimeout;

                var idleVehicles = await dbContext.Vehicles
                    .Where(v => (v.Deleted == null || v.Deleted == false)
                             && v.VehicleStatusId != StatusNeedCheck
                             && v.VehicleStatusId != StatusRented
                             && v.VehicleStatusId != StatusInService
                             && (v.BatteryLevel < 15 || v.LastActivity < idleThreshold))
                    .ToListAsync();

                var lostRideVehicles = await dbContext.Vehicles
                    .Where(v => (v.Deleted == null || v.Deleted == false)
                             && v.VehicleStatusId == StatusRented
                             && v.LastActivity < rideThreshold
                             && dbContext.Rentals.Any(r => r.VehicleId == v.Id
                                                        && r.EndTime == null
                                                        && r.StartTime < rideThreshold))
                    .ToListAsync();

                if (!idleVehicles.Any() && !lostRideVehicles.Any())
                {
                    return;
                }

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

                foreach (var vehicle in lostRideVehicles)
                {
                    _logger.LogWarning(
                        "Vehicle ID {Id} marked as NeedCheck. Reason: connection lost during ride, LastActivity = {Activity}",
                        vehicle.Id,
                        vehicle.LastActivity);

                    vehicle.VehicleStatusId = StatusNeedCheck;
                }

                await dbContext.SaveChangesAsync();

                _logger.LogInformation(
                    "Updated {Count} vehicles to 'NeedCheck' ({Idle} idle/low battery, {Lost} lost during ride).",
                    idleVehicles.Count + lostRideVehicles.Count,
                    idleVehicles.Count,
                    lostRideVehicles.Count);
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