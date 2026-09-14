using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace RestaurantPos.Web.Services.Backup;

public sealed record PgToolResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>
    /// pg_dump reports everything on stderr, including warnings on a run that succeeded. Only the
    /// tail is worth showing: the last line is the actual complaint, the rest is context.
    /// </summary>
    public string Message
    {
        get
        {
            var lines = StdErr
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .TakeLast(3);

            var text = string.Join(" ", lines);

            return text.Length > 0 ? text : $"Exited with code {ExitCode}.";
        }
    }
}

/// <summary>
/// Runs the Postgres client tools. Everything that knows about process arguments, passwords and
/// tool versions is here; nothing above this class builds a command line.
///
/// The tools are invoked by absolute path rather than through PATH. A machine can have several
/// Postgres versions installed and a shell that resolves to the wrong one, and pg_dump refuses to
/// read a server newer than itself — an error that would only appear after an upgrade, on the
/// client's machine.
/// </summary>
public sealed class PgToolRunner
{
    private readonly BackupOptions _options;
    private readonly string _connectionString;
    private readonly ILogger<PgToolRunner> _logger;

    private PgTools? _tools;

    public PgToolRunner(
        IOptions<BackupOptions> options,
        IConfiguration configuration,
        ILogger<PgToolRunner> logger)
    {
        _options = options.Value;
        _logger = logger;

        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
    }

    public sealed record PgTools(string DumpPath, string RestorePath, string Version)
    {
        public int Major =>
            int.TryParse(Version.Split('.')[0], out var major) ? major : 0;
    }

    public string DatabaseName => new NpgsqlConnectionStringBuilder(_connectionString).Database ?? "";

    // ---- discovery ----

    /// <summary>
    /// Locates pg_dump and pg_restore, once per process. Throws with something an installer can
    /// act on, because this failing means the client install is incomplete.
    /// </summary>
    public PgTools Tools()
    {
        if (_tools is not null) return _tools;

        foreach (var folder in CandidateFolders())
        {
            var dump = Path.Combine(folder, ExeName("pg_dump"));
            var restore = Path.Combine(folder, ExeName("pg_restore"));

            if (!File.Exists(dump) || !File.Exists(restore)) continue;

            var version = ReadVersion(dump);

            if (version is null) continue;

            _logger.LogInformation("Using Postgres client tools {Version} from {Folder}", version, folder);

            return _tools = new PgTools(dump, restore, version);
        }

        throw new InvalidOperationException(
            "Couldn't find pg_dump and pg_restore. Set Backup:PostgresBinPath in appsettings to the " +
            @"Postgres bin folder, e.g. C:\Program Files\PostgreSQL\18\bin.");
    }

    private IEnumerable<string> CandidateFolders()
    {
        // Configured wins outright: if it is set and wrong, say so rather than silently using
        // whatever else the machine happens to have.
        if (!string.IsNullOrWhiteSpace(_options.PostgresBinPath))
        {
            yield return _options.PostgresBinPath!;
            yield break;
        }

        // Shipped beside the app. This is what a client install should look like.
        yield return Path.Combine(AppContext.BaseDirectory, "pgtools");

        if (OperatingSystem.IsWindows())
        {
            foreach (var folder in InstalledOnWindows()) yield return folder;
        }
        else
        {
            yield return "/usr/bin";
            yield return "/usr/local/bin";
            yield return "/usr/lib/postgresql/18/bin";
        }
    }

    /// <summary>Newest first, so a machine with 17 and 18 installed dumps with 18.</summary>
    private static IEnumerable<string> InstalledOnWindows()
    {
        const string root = @"C:\Program Files\PostgreSQL";

        if (!Directory.Exists(root)) yield break;

        var versions = Directory.GetDirectories(root)
            .Select(path => (Path: path, Version: int.TryParse(Path.GetFileName(path), out var v) ? v : 0))
            .OrderByDescending(x => x.Version);

        foreach (var (path, _) in versions) yield return Path.Combine(path, "bin");
    }

    private static string ExeName(string name) =>
        OperatingSystem.IsWindows() ? $"{name}.exe" : name;

    private string? ReadVersion(string exePath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exePath, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;

            var text = process.StandardOutput.ReadToEnd();

            process.WaitForExit(10_000);

            // "pg_dump (PostgreSQL) 18.4"
            var match = Regex.Match(text, @"(\d+)(?:\.(\d+))?");

            return match.Success ? match.Value : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't read a version from {Path}", exePath);
            return null;
        }
    }

    /// <summary>Server version, which is not necessarily the tool version.</summary>
    public async Task<string> ServerVersionAsync(CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);

        await connection.OpenAsync(ct);

        return connection.PostgreSqlVersion.ToString();
    }

    /// <summary>
    /// pg_dump can read servers older than itself but not newer. Checked before every dump rather
    /// than at startup, because the server is what gets upgraded underneath a running install.
    /// </summary>
    public async Task EnsureToolsAreUsableAsync(CancellationToken ct = default)
    {
        var tools = Tools();
        var server = await ServerVersionAsync(ct);

        var serverMajor = int.TryParse(server.Split('.')[0], out var major) ? major : 0;

        if (tools.Major < serverMajor)
        {
            throw new InvalidOperationException(
                $"pg_dump {tools.Version} can't back up PostgreSQL {server}. " +
                "Point Backup:PostgresBinPath at the bin folder of the newer version.");
        }
    }

    // ---- the tools ----

    /// <summary>
    /// Custom format, which is what pg_restore reads and what allows a selective restore later.
    ///
    /// --no-owner and --no-privileges matter more than they look: without them the dump carries
    /// the role names from this machine, and restoring onto an install whose Postgres user is
    /// named differently fails on every object.
    /// </summary>
    public Task<PgToolResult> DumpAsync(string destinationFile, CancellationToken ct = default)
    {
        var connection = new NpgsqlConnectionStringBuilder(_connectionString);

        var args = new List<string>
        {
            "--format=custom",
            "--compress=6",
            "--no-owner",
            "--no-privileges",
            "--file", destinationFile
        };

        AddConnection(args, connection);

        return RunAsync(Tools().DumpPath, args, connection.Password, ct);
    }

    /// <summary>
    /// Used by restore, in phase 2. --clean --if-exists drops what is there first, so this runs
    /// against a database that already holds data — which is the whole point.
    ///
    /// --single-transaction means a failure part way leaves the database exactly as it was.
    /// </summary>
    public Task<PgToolResult> RestoreAsync(string dumpFile, CancellationToken ct = default)
    {
        var connection = new NpgsqlConnectionStringBuilder(_connectionString);

        var args = new List<string>
        {
            "--clean",
            "--if-exists",
            "--no-owner",
            "--no-privileges",
            "--single-transaction",
            "--exit-on-error"
        };

        AddConnection(args, connection);

        args.Add(dumpFile);

        return RunAsync(Tools().RestorePath, args, connection.Password, ct);
    }

    private static void AddConnection(List<string> args, NpgsqlConnectionStringBuilder connection)
    {
        args.Add("--dbname");
        args.Add(connection.Database ?? "");

        args.Add("--host");
        args.Add(connection.Host ?? "localhost");

        args.Add("--port");
        args.Add(connection.Port.ToString());

        if (!string.IsNullOrWhiteSpace(connection.Username))
        {
            args.Add("--username");
            args.Add(connection.Username!);
            args.Add("--no-password");
        }
    }

    /// <summary>
    /// The password goes in the environment, never in the argument list — arguments are readable
    /// by any process on the machine.
    /// </summary>
    private async Task<PgToolResult> RunAsync(
        string exePath, IEnumerable<string> args, string? password, CancellationToken ct)
    {
        var info = new ProcessStartInfo(exePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args) info.ArgumentList.Add(arg);

        if (!string.IsNullOrEmpty(password)) info.Environment["PGPASSWORD"] = password;

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"Couldn't start {Path.GetFileName(exePath)}.");

        // Read both pipes before waiting. A tool that fills one of them while nothing is draining
        // it blocks forever, and pg_restore is chatty enough to do exactly that.
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);

        timeout.CancelAfter(TimeSpan.FromSeconds(_options.ToolTimeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't kill {Tool} after timeout", Path.GetFileName(exePath));
            }

            throw;
        }

        return new PgToolResult(process.ExitCode, await stdout, await stderr);
    }
}