using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Services;
using SqlSync.Data;
using SqlSync.Data.Repositories;
using SqlSync.SyncEngine;
using SqlSync.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Real server names and passwords live in appsettings.Local.json, which is not committed or published.
// Environment variables and command-line arguments are re-added so they still take priority.
builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

builder.Services.AddControllersWithViews();

// Persist DataProtection keys so auth cookies survive app pool recycles
var keyRing = builder.Configuration["DataProtection:KeyPath"] ?? @"C:\SqlSync\keys";
System.IO.Directory.CreateDirectory(keyRing);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyRing))
    .SetApplicationName("SqlSync");

// Authentication
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = SessionValidator.ValidateAsync;
    });
builder.Services.AddAuthorization();

// Central DB
var centralCs = builder.Configuration.GetConnectionString("CentralDb")!;
builder.Services.AddSingleton(new DbConnectionFactory(centralCs));

// Repositories
builder.Services.AddScoped<IInstanceRepository, InstanceRepository>();
builder.Services.AddScoped<ISyncGroupRepository, SyncGroupRepository>();
builder.Services.AddScoped<ISyncHistoryRepository, SyncHistoryRepository>();
builder.Services.AddScoped<IEmailReportRepository, EmailReportRepository>();
builder.Services.AddScoped<IAgRoleMismatchRepository, AgRoleMismatchRepository>();
builder.Services.AddScoped<IMismatchAlertConfigRepository, MismatchAlertConfigRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();

// Services
builder.Services.AddScoped<InstanceService>();
builder.Services.AddScoped<SyncGroupService>();
builder.Services.AddScoped<ValidationService>();
builder.Services.AddScoped<IEmailReportService, WebEmailReportService>();
builder.Services.AddScoped<IAgRoleCheckService, WebAgRoleCheckService>();
builder.Services.AddScoped<SyncOrchestrator>();
builder.Services.AddScoped<AuthService>();

var app = builder.Build();

// Seed default admin account
using (var scope = app.Services.CreateScope())
{
    try
    {
        var authService = scope.ServiceProvider.GetRequiredService<AuthService>();
        await authService.SeedDefaultAdminAsync(app.Configuration["DefaultAdmin:Password"]);
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Could not create the default admin account. Ensure 02_CreateAuthTables.sql has been run and DefaultAdmin:Password is set.");
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

if (app.Configuration.GetValue("ForceHttps", false))
{
    app.UseHttpsRedirection();
}
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
