using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using TransportApi.Services;

namespace TransportApi.Models;

public partial class Vehicle
{
    public int Id { get; set; }

    public sbyte? BatteryLevel { get; set; }

    public decimal? PositionX { get; set; }

    public decimal? PositionY { get; set; }

    public string? QrCode { get; set; }

    public DateTime? LastActivity { get; set; }

    public int? BatteryCapacity { get; set; }

    public int? ElectricityConsumption { get; set; }

    public DateTime? ScanTime { get; set; }

    public string? Model { get; set; }

    public bool? Deleted { get; set; }

    public int VehicleTypeId { get; set; }

    public int VehicleStatusId { get; set; }

    public bool In_Zone { get; set; }

    // Skrót SHA-256 klucza urządzenia (sam klucz nie jest przechowywany). Nie jest wysyłany w odpowiedziach API.
    [JsonIgnore]
    public string? DeviceKeyHash { get; set; }

    // Wersja klucza urządzenia; każde wygenerowanie nowego klucza zwiększa ją o 1 i unieważnia poprzedni klucz.
    [JsonIgnore]
    public int KeyVersion { get; set; }

    // Pole wyliczane (nie istnieje w bazie): pojazd jest wypożyczony, ale od ponad
    // RideConnection.OfflineTimeout (1 min) nie przesłał telemetrii. Zwracane w GET /api/Vehicle.
    [NotMapped]
    public bool ConnectionLost => VehicleStatusId == 2 && RideConnection.IsSilent(LastActivity, DateTime.UtcNow);

    public virtual Rental? Rental { get; set; }

    public virtual ICollection<Report> Reports { get; set; } = new List<Report>();

    public virtual ICollection<RouteHistory> RouteHistories { get; set; } = new List<RouteHistory>();

    public virtual VehicleStatus? VehicleStatus { get; set; }

    public virtual VehicleType? VehicleType { get; set; }
}