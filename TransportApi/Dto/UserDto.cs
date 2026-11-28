using TransportApi.Models;

namespace TransportApi.Dto;

// Dane użytkownika zwracane przez API (bez PasswordHash i ResetLink)
public class UserDto
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
    public string Email { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool? Deleted { get; set; }
    public decimal OustandingBalances { get; set; }
    public bool? IsBlocked { get; set; }
    public string? BlockedReason { get; set; }
    public int RoleId { get; set; }
    public int? CardId { get; set; }

    public static UserDto FromUser(User user) => new UserDto
    {
        Id = user.Id,
        Name = user.Name,
        Email = user.Email,
        CreatedAt = user.CreatedAt,
        UpdatedAt = user.UpdatedAt,
        Deleted = user.Deleted,
        OustandingBalances = user.OustandingBalances,
        IsBlocked = user.IsBlocked,
        BlockedReason = user.BlockedReason,
        RoleId = user.RoleId,
        CardId = user.CardId
    };
}
