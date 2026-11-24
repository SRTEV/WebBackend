using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TransportApi.Models;

public partial class User
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
    // Hash hasła i token resetu nigdy nie są zwracane w odpowiedziach API
    [JsonIgnore]
    public string PasswordHash { get; set; } = null!;
    public string Email { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    // Token resetu hasła (podpisany JWT ważny 15 minut). Przechowywany, aby był jednorazowy.
    [JsonIgnore]
    public string? ResetLink { get; set; }
    public bool? Deleted { get; set; }
    public decimal OustandingBalances { get; set; }
    public bool? IsBlocked { get; set; }
    public string? BlockedReason { get; set; }
    public int RoleId { get; set; }
    public int? CardId { get; set; }
    public virtual Card? Card { get; set; }

    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();
    public virtual ICollection<Rental> Rentals { get; set; } = new List<Rental>();
    public virtual ICollection<Report> Reports { get; set; } = new List<Report>();
    public virtual Role Role { get; set; } = null!;
    public virtual UsersResult? UsersResult { get; set; }
}


