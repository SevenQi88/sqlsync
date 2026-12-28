using System.ComponentModel.DataAnnotations;

namespace SqlSync.Web.Models;

public class CreateUserViewModel
{
    [Required, MaxLength(100)] public string Username { get; set; } = "";
    [Required, MaxLength(200)] public string DisplayName { get; set; } = "";
    [Required, DataType(DataType.Password), MinLength(6)] public string Password { get; set; } = "";
    [Required, DataType(DataType.Password), Compare(nameof(Password))] public string ConfirmPassword { get; set; } = "";
    [Required] public string Role { get; set; } = "User";
}
