using System.ComponentModel.DataAnnotations;

namespace SqlSync.Web.Models;

public class CreateAdAccountViewModel
{
    [Required, MaxLength(300), Display(Name = "AD User or Group")] public string AccountName { get; set; } = "";
    [Required, MaxLength(200), Display(Name = "Display Name")] public string DisplayName { get; set; } = "";
    [Required, RegularExpression("User|SysAdmin")] public string Role { get; set; } = "User";
}
