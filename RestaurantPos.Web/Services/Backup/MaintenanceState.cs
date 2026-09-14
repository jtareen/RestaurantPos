namespace RestaurantPos.Web.Services.Backup;

/// <summary>
/// Whether the app is currently unusable, and why.
///
/// Two audiences need telling, by two different mechanisms. Waiters already holding a circuit are
/// told through <see cref="Changed"/>, which the layout listens to — they never issue another HTTP
/// request, so middleware would never see them. Anyone loading a page or signing in is stopped by
/// <see cref="MaintenanceMiddleware"/> instead.
/// </summary>
public sealed class MaintenanceState
{
    private readonly ILogger<MaintenanceState> _logger;

    public MaintenanceState(ILogger<MaintenanceState> logger) => _logger = logger;

    public bool IsActive { get; private set; }

    /// <summary>Shown on the overlay. Plain language — waiters read this.</summary>
    public string Message { get; private set; } = "";

    /// <summary>
    /// Set when the work finished but the app has not been restarted. The overlay stays up,
    /// because what is in memory no longer matches what is in the database.
    /// </summary>
    public bool RestartRequired { get; private set; }

    public event Action? Changed;

    public void Enter(string message)
    {
        IsActive = true;
        Message = message;
        RestartRequired = false;

        _logger.LogWarning("Maintenance mode on: {Message}", message);

        Changed?.Invoke();
    }

    public void Update(string message)
    {
        if (!IsActive) return;

        Message = message;

        Changed?.Invoke();
    }

    /// <summary>Work is done but memory is stale. The overlay stays up until the process restarts.</summary>
    public void AwaitRestart(string message)
    {
        IsActive = true;
        RestartRequired = true;
        Message = message;

        _logger.LogWarning("Maintenance mode holding for restart: {Message}", message);

        Changed?.Invoke();
    }

    public void Exit()
    {
        IsActive = false;
        RestartRequired = false;
        Message = "";

        _logger.LogInformation("Maintenance mode off");

        Changed?.Invoke();
    }
}

/// <summary>
/// Refuses page loads and sign-ins while a restore is running. Deliberately not a redirect: a
/// redirect to a Blazor page would start a new circuit against a database that is mid-restore.
/// This returns a plain page and nothing else.
/// </summary>
public sealed class MaintenanceMiddleware(RequestDelegate next, MaintenanceState state)
{
    /// <summary>
    /// The download endpoint stays open. If a restore has just gone wrong, the safety backup is
    /// exactly what the owner needs to be able to reach.
    /// </summary>
    private static readonly string[] Allowed =
    [
        "/settings/backup",
        "/_blazor",
        "/_framework",
        "/media",
        "/css",
        "/js",
        "/lib",
        "/favicon"
    ];

    public async Task InvokeAsync(HttpContext context)
    {
        if (!state.IsActive)
        {
            await next(context);
            return;
        }

        var path = context.Request.Path.Value ?? "";

        if (Allowed.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "text/html; charset=utf-8";

        // Self-contained: no stylesheet, no script, nothing that needs the app to be working.
        // $$ so a single { is literal CSS and {{ }} is the interpolation hole. With one $ every
        // brace in the stylesheet would be read as the start of an expression.
        await context.Response.WriteAsync($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Please wait</title>
              <style>
                body { font-family: system-ui, sans-serif; background: #F6F7F9; color: #1E252E;
                       display: grid; place-items: center; min-height: 100vh; margin: 0; }
                .card { background: #fff; padding: 2rem; border-radius: .75rem; max-width: 22rem;
                        text-align: center; box-shadow: 0 2px 12px rgba(0,0,0,.08); }
                h1 { font-size: 1.1rem; margin: 0 0 .5rem; }
                p { margin: 0; font-size: .9rem; color: #5A6472; }
              </style>
              <meta http-equiv="refresh" content="10">
            </head>
            <body>
              <div class="card">
                <h1>The till is being worked on</h1>
                <p>{{System.Net.WebUtility.HtmlEncode(state.Message)}}</p>
                <p>This page will come back on its own.</p>
              </div>
            </body>
            </html>
            """);
    }
}