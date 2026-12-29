using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Hosting.Server;

namespace SqlSync.Web.Services;

// Tells whether people can sign in with their Windows account. IIS identifies them, or the website itself when it runs without IIS.
public class WindowsSignIn
{
    private readonly IServerIntegratedAuth? _server;

    public WindowsSignIn(IServiceProvider services) => _server = services.GetService<IServerIntegratedAuth>();

    // In IIS, Windows Authentication must be turned on for the site. Without IIS it is always on.
    public bool IsEnabled => _server?.IsEnabled ?? true;

    public string Scheme => _server?.AuthenticationScheme ?? NegotiateDefaults.AuthenticationScheme;
}
