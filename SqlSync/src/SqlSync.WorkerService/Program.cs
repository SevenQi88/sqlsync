using SqlSync.Core.Interfaces;
using SqlSync.Core.Services;
using SqlSync.Data;
using SqlSync.Data.Repositories;
using SqlSync.SyncEngine;
using SqlSync.WorkerService;
using SqlSync.WorkerService.Services;

var builder = Host.CreateApplicationBuilder(args);

// Real server names and passwords live in appsettings.Local.json, which is not committed or published.
// Environment variables and command-line arguments are re-added so they still take priority.
builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SqlSync Synchronization Service";
});

// Central DB connection factory
var centralCs = builder.Configuration.GetConnectionString("CentralDb")!;
builder.Services.AddSingleton(new DbConnectionFactory(centralCs));

// Repositories
builder.Services.AddScoped<IInstanceRepository, InstanceRepository>();
builder.Services.AddScoped<ISyncGroupRepository, SyncGroupRepository>();
builder.Services.AddScoped<ISyncHistoryRepository, SyncHistoryRepository>();
builder.Services.AddScoped<IEmailReportRepository, EmailReportRepository>();
builder.Services.AddScoped<IAgRoleMismatchRepository, AgRoleMismatchRepository>();
builder.Services.AddScoped<IMismatchAlertConfigRepository, MismatchAlertConfigRepository>();

// Services
builder.Services.AddScoped<IEmailReportService, EmailReportService>();
builder.Services.AddScoped<IAgRoleCheckService, AgRoleCheckService>();
builder.Services.AddScoped<SyncOrchestrator>();

// Hosted worker
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
