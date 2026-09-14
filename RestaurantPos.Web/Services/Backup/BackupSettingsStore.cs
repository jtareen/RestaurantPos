using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Backup;

/// <summary>
/// Loads the backup settings once and keeps them in memory. Same pattern as
/// <c>PrintingSettingsStore</c>, minus the appsettings fallback — there is no equivalent of
/// "keep printing anyway" here, so a first run just gets the defaults.
/// </summary>
public sealed class BackupSettingsStore
{
    private static readonly JsonSerializerOptions Serializer = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IDbContextFactory<AppDbContext> _contexts;
    private readonly ILogger<BackupSettingsStore> _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private volatile BackupSettings? _cache;

    public BackupSettingsStore(
        IDbContextFactory<AppDbContext> contexts,
        ILogger<BackupSettingsStore> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public BackupSettings Current => _cache ?? BackupSettings.Default();

    /// <summary>Call once at startup, after the migration. Safe to call again at any time.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        var row = await db.BackupSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Key == BackupSettingsRecord.SingletonKey, ct);

        if (row is null)
        {
            _logger.LogInformation("No stored backup settings; writing defaults");

            await SaveAsync(BackupSettings.Default(), ct);
            return;
        }

        try
        {
            _cache = JsonSerializer.Deserialize<BackupSettings>(row.Payload, Serializer)
                     ?? BackupSettings.Default();
        }
        catch (JsonException ex)
        {
            // Defaults rather than nothing: a bad row must not be the reason there are no backups.
            _logger.LogError(ex, "Stored backup settings could not be read; using defaults");

            _cache = BackupSettings.Default();
        }
    }

    public async Task SaveAsync(BackupSettings settings, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct);

        try
        {
            await using var db = await _contexts.CreateDbContextAsync(ct);

            var payload = JsonSerializer.Serialize(settings, Serializer);

            var row = await db.BackupSettings
                .FirstOrDefaultAsync(r => r.Key == BackupSettingsRecord.SingletonKey, ct);

            if (row is null)
            {
                db.Add(new BackupSettingsRecord
                {
                    Key = BackupSettingsRecord.SingletonKey,
                    Payload = payload,
                    UpdatedAtUtc = DateTime.UtcNow
                });
            }
            else
            {
                row.Payload = payload;
                row.UpdatedAtUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);

            // Cache a copy: the settings page keeps editing the object it just handed over.
            _cache = Clone(settings);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public static BackupSettings Clone(BackupSettings settings) =>
        JsonSerializer.Deserialize<BackupSettings>(
            JsonSerializer.Serialize(settings, Serializer), Serializer) ?? BackupSettings.Default();
}