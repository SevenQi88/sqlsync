using System.ComponentModel.DataAnnotations;

namespace SqlSync.Web.Models;

public class EditUserViewModel
{
    public int UserId { get; set; }
    [Required, MaxLength(100)] public string Username { get; set; } = "";
    [Required, MaxLength(200)] public string DisplayName { get; set; } = "";
    [Required] public string Role { get; set; } = "User";
    public bool IsActive { get; set; } = true;
    public int[] GroupIds { get; set; } = Array.Empty<int>();
    public bool IsWindows { get; set; }
    public bool IsWindowsGroup { get; set; }
    public string? NewPassword { get; set; }
}
