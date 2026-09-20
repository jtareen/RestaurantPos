using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RestaurantPos.Data;

namespace RestaurantPos.Web.Services.Licensing;

public sealed class LicensingOptions
{
    /// <summary>Set in Program.cs: {DataRoot}\license\license.rplic on an installed machine.</summary>
    public string FilePath { get; set; } = "";
}

public enum LicenseState
{
    /// <summary>Debug build with no license file. Never happens in a Release build.</summary>
    DevelopmentBuild,

    Missing,
    Invalid,
    WrongMachine,

    /// <summary>The PC's clock is earlier than dates already recorded, i.e. it was turned back.</summary>
    ClockProblem,

    /// <summary>This build was released after the license's update period ended.</summary>
    UpdateNotCovered,

    Valid,
    ExpiringSoon,

    /// <summary>Past the end date but inside the grace period. Everything still works.</summary>
    Grace,

    Expired
}

public sealed record LicenseStatus(
    LicenseState State,
    LicenseData? License,
    string MachineCode,
    string Message,
    int? DaysLeft)
{
    /// <summary>
    /// Whether new business may start: opening a business day, creating or sending an order.
    /// Everything else (signing in, settling open bills, closing the day, reports, backups,
    /// restore, settings) works in every state. The restaurant's records stay theirs.
    /// </summary>
    public bool CanOperate => State is LicenseState.Valid or LicenseState.ExpiringSoon
        or LicenseState.Grace or LicenseState.DevelopmentBuild;

    /// <summary>Whether the owner should be shown a banner.</summary>
    public bool NeedsAttention => State is not (LicenseState.Valid or LicenseState.DevelopmentBuild);
}

public sealed record LicenseInstallResult(bool Succeeded, string Message);

/// <summary>
/// Holds the installed license and decides what it means right now. Singleton.
///
/// Verification happens once, when the file is loaded. The dates are re-evaluated on every read
/// of <see cref="Current"/>, which is cheap, so an expiry at midnight takes effect at midnight
/// without anything having to notice.
/// </summary>
public sealed class LicenseService
{
    private const int WarnDays = 30;
    private const int MaxFileChars = 64 * 1024;

    /// <summary>Slack for time zones and a PC clock that is a few hours out.</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromDays(1);

    private static readonly CultureInfo Display = CultureInfo.InvariantCulture;

    private readonly LicensingOptions _options;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<LicenseService> _logger;
    private readonly DateOnly? _buildDate = ReadBuildDate();
    private readonly Lock _gate = new();

    private LicenseData? _license;
    private string? _loadProblem;
    private DateTime? _latestRecordedUtc;
    private LicenseState? _lastReported;

    public LicenseService(
        IOptions<LicensingOptions> options,
        IDbContextFactory<AppDbContext> dbFactory,
        TimeProvider time,
        ILogger<LicenseService> logger)
    {
        _options = options.Value;
        _dbFactory = dbFactory;
        _time = time;
        _logger = logger;
    }

    public string MachineCode { get; } = Licensing.MachineCode.ForThisMachine();

    /// <summary>Raised when the state changes or a license is installed. Components re-render on it.</summary>
    public event Action? Changed;

    public LicenseStatus Current => Evaluate();

    /// <summary>For the service layer: null when new business may start, otherwise what to tell the user.</summary>
    public string? BlockReason()
    {
        var status = Current;
        return status.CanOperate ? null : status.Message;
    }

    // ---- lifecycle ------------------------------------------------------------------------

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        Load();
        await CheckAsync(ct);

        var status = Current;
        _logger.LogInformation("License {State}: {Message} (machine {Machine})",
            status.State, status.Message, MachineCode);
    }

    /// <summary>Called periodically by <see cref="LicenseMonitor"/>.</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        await RefreshClockAsync(ct);

        var state = Current.State;
        bool changed;

        lock (_gate)
        {
            changed = _lastReported != state;
            _lastReported = state;
        }

        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// The latest business day ever opened is the high-water mark for the clock. It lives in the
    /// database, which the client has no password for, so it survives reboots and cannot simply
    /// be deleted. A clock turned back past it is a clock that was tampered with (or badly set).
    /// </summary>
    private async Task RefreshClockAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var latest = await db.BusinessDays.MaxAsync(d => (DateTime?)d.OpenedAtUtc, ct);

            lock (_gate) _latestRecordedUtc = latest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the last known value. A database hiccup must not look like a clock problem.
            _logger.LogWarning(ex, "Couldn't read the latest business day for the license clock check");
        }
    }

    private void Load()
    {
        LicenseData? license = null;
        string? problem = null;

        if (File.Exists(_options.FilePath))
        {
            try
            {
                license = LicenseVerifier.Read(File.ReadAllText(_options.FilePath));
            }
            catch (LicenseFormatException ex)
            {
                problem = ex.Message;
                _logger.LogWarning("License file {Path} rejected: {Reason}", _options.FilePath, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = "The license file could not be read.";
                _logger.LogError(ex, "Couldn't read license file {Path}", _options.FilePath);
            }
        }

        lock (_gate)
        {
            _license = license;
            _loadProblem = problem;
        }
    }

    // ---- install --------------------------------------------------------------------------

    /// <summary>
    /// Checks a license file before it replaces anything, so a wrong file from WhatsApp can never
    /// knock out a working license. The previous file is kept as license.previous.rplic.
    /// </summary>
    public async Task<LicenseInstallResult> InstallAsync(Stream upload, CancellationToken ct = default)
    {
        string text;

        using (var reader = new StreamReader(upload))
        {
            var buffer = new char[MaxFileChars + 1];
            var read = await reader.ReadBlockAsync(buffer, ct);

            if (read > MaxFileChars) return new(false, "That file is far too large to be a license.");

            text = new string(buffer, 0, read);
        }

        LicenseData candidate;

        try
        {
            candidate = LicenseVerifier.Read(text);
        }
        catch (LicenseFormatException ex)
        {
            return new(false, ex.Message);
        }

        if (!Licensing.MachineCode.AreSame(candidate.MachineCode, MachineCode))
        {
            return new(false,
                $"This license is for machine {candidate.MachineCode}, but this PC is {MachineCode}. " +
                "Send this PC's code to Quetech.");
        }

        if (Today() > candidate.GraceEndsOn)
        {
            return new(false, $"This license ended on {Date(candidate.ValidUntil)} and can no longer be installed.");
        }

        LicenseData? existing;
        lock (_gate) existing = _license;

        if (existing is not null && existing.LicenseId != candidate.LicenseId
            && candidate.ValidUntil < existing.ValidUntil)
        {
            return new(false,
                $"The installed license ({existing.LicenseId}) runs until {Date(existing.ValidUntil)}, " +
                $"later than this one. Keeping the installed license.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_options.FilePath)!);

        var staging = _options.FilePath + ".tmp";
        await File.WriteAllTextAsync(staging, text, ct);

        if (File.Exists(_options.FilePath))
        {
            File.Copy(_options.FilePath, Path.ChangeExtension(_options.FilePath, ".previous.rplic"), overwrite: true);
        }

        File.Move(staging, _options.FilePath, overwrite: true);

        Load();
        await CheckAsync(ct);
        Changed?.Invoke();

        _logger.LogInformation("Installed license {LicenseId}, valid until {ValidUntil}",
            candidate.LicenseId, candidate.ValidUntil);

        return new(true, $"License {candidate.LicenseId} installed. {Current.Message}");
    }

    // ---- evaluation -----------------------------------------------------------------------

    private LicenseStatus Evaluate()
    {
        LicenseData? license;
        string? problem;
        DateTime? latestRecorded;

        lock (_gate)
        {
            license = _license;
            problem = _loadProblem;
            latestRecorded = _latestRecordedUtc;
        }

        if (license is null)
        {
            if (problem is not null)
            {
                return Status(LicenseState.Invalid, null, problem + " Install a valid license from Quetech.");
            }

#if DEBUG
            return Status(LicenseState.DevelopmentBuild, null, "Development build: the license is not enforced.");
#else
            return Status(LicenseState.Missing, null,
                "RestaurantPos is not activated on this PC yet. Send the machine code to Quetech to receive a license.");
#endif
        }

        if (!Licensing.MachineCode.AreSame(license.MachineCode, MachineCode))
        {
            return Status(LicenseState.WrongMachine, license,
                $"This license belongs to a different PC ({license.MachineCode}). " +
                $"Send this PC's code, {MachineCode}, to Quetech.");
        }

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var today = Today();

        if ((latestRecorded is { } latest && nowUtc < latest - ClockTolerance)
            || today < license.IssuedOn.AddDays(-1))
        {
            return Status(LicenseState.ClockProblem, license,
                "This PC's date is earlier than dates RestaurantPos has already recorded. " +
                "Set the correct date and time in Windows.");
        }

        if (_buildDate is { } built && built > license.EffectiveUpdatesUntil.AddDays(license.GraceDays))
        {
            return Status(LicenseState.UpdateNotCovered, license,
                $"This version of RestaurantPos was released after your license's update period ended " +
                $"({Date(license.EffectiveUpdatesUntil)}). Renew with Quetech to use it.");
        }

        if (today <= license.ValidUntil)
        {
            var daysLeft = license.ValidUntil.DayNumber - today.DayNumber;

            return daysLeft <= WarnDays
                ? Status(LicenseState.ExpiringSoon, license,
                    $"Your license ends on {Date(license.ValidUntil)} ({Days(daysLeft)} left). " +
                    "Contact Quetech to renew.", daysLeft)
                : Status(LicenseState.Valid, license, $"Licensed until {Date(license.ValidUntil)}.", daysLeft);
        }

        if (today <= license.GraceEndsOn)
        {
            var graceLeft = license.GraceEndsOn.DayNumber - today.DayNumber;

            return Status(LicenseState.Grace, license,
                $"Your license ended on {Date(license.ValidUntil)}. RestaurantPos keeps working until " +
                $"{Date(license.GraceEndsOn)} ({Days(graceLeft)}); after that, new orders stop until " +
                "it is renewed. Contact Quetech.", graceLeft);
        }

        return Status(LicenseState.Expired, license,
            $"Your license ended on {Date(license.ValidUntil)}. New orders and business days are paused " +
            "until it is renewed. Reports, open bills and backups are still available. Contact Quetech.");
    }

    private LicenseStatus Status(LicenseState state, LicenseData? license, string message, int? daysLeft = null) =>
        new(state, license, MachineCode, message, daysLeft);

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    private static string Date(DateOnly date) => date.ToString("d MMM yyyy", Display);

    private static string Days(int n) => n == 1 ? "1 day" : $"{n} days";

    /// <summary>Stamped into the assembly at build time; see the AssemblyMetadata item in the csproj.</summary>
    private static DateOnly? ReadBuildDate()
    {
        var value = typeof(LicenseService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildDateUtc")?.Value;

        return DateOnly.TryParseExact(value, "yyyy-MM-dd", Display, DateTimeStyles.None, out var date)
            ? date
            : null;
    }
}

/// <summary>
/// Re-checks every 15 minutes, so banners appear and disappear on their own (at midnight on the
/// last day, for instance) and the clock check follows newly opened business days.
/// </summary>
public sealed class LicenseMonitor(LicenseService licenses, ILogger<LicenseMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await licenses.CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Never let a failed check take the host down with it.
                    logger.LogWarning(ex, "License check failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
