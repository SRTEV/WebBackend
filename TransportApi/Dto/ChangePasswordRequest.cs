namespace TransportApi.Dto;

public class ChangePasswordRequest
{
    public string NewPassword { get; set; } = null!;
    public string Token { get; set; } = null!;
}
