using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VideoFileMonitor.Data;
using VideoFileMonitor.Data.Models;

namespace VideoFileMonitor.Services;

/// <summary>
/// Singleton service that owns the current application configuration.
/// Config is persisted in SQLite and editable at runtime via the Settings UI.
/// </summary>
public sealed class AppConfigService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<AppConfigService> _logger;

    private AppSettings _current = new();
    private readonly object _lock = new();

    public event Action? ConfigChanged;

    public AppConfigService(IDbContextFactory<AppDbContext> dbFactory, ILogger<AppConfigService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>Load settings from SQLite on startup.</summary>
    public async Task LoadAsync()
    {
        await using AppDbContext db = _dbFactory.CreateDbContext();
        AppSettings? row = await db.AppSettings.FirstOrDefaultAsync();
        lock (_lock)
        {
            _current = row ?? new AppSettings { Id = 1 };
        }
        _logger.LogInformation("Configuration loaded.");
    }

    public AppSettings Current
    {
        get { lock (_lock) { return _current; } }
    }

    public List<string> GetMonitoredFolders()
    {
        return JsonSerializer.Deserialize<List<string>>(_current.MonitoredFoldersJson) ?? [];
    }

    public List<string> GetExtensions()
    {
        return JsonSerializer.Deserialize<List<string>>(_current.ExtensionsJson) ?? [];
    }

    /// <summary>
    /// Validates and persists new settings. Fires ConfigChanged on success.
    /// Returns null on success or an error message string on failure.
    /// </summary>
    public async Task<string?> SaveAsync(AppSettings settings)
    {
        // Validate destination folder
        string? destValidation = ValidateFolderAccess(settings.DestinationFolder);
        if (destValidation is not null)
        {
            return $"Destination folder: {destValidation}";
        }

        // Validate each monitored folder
        List<string> folders = JsonSerializer.Deserialize<List<string>>(settings.MonitoredFoldersJson) ?? [];
        foreach (string folder in folders)
        {
            string? folderValidation = ValidateFolderAccess(folder);
            if (folderValidation is not null)
            {
                return $"Monitored folder '{folder}': {folderValidation}";
            }
        }

        settings.ConcurrentTransfers = Math.Clamp(settings.ConcurrentTransfers, 1, 10);
        settings.HistoryRetentionDays = Math.Clamp(settings.HistoryRetentionDays, 1, 365);

        await using AppDbContext db = _dbFactory.CreateDbContext();
        AppSettings? existing = await db.AppSettings.FirstOrDefaultAsync();
        if (existing is null)
        {
            settings.Id = 1;
            db.AppSettings.Add(settings);
        }
        else
        {
            existing.MonitoredFoldersJson = settings.MonitoredFoldersJson;
            existing.DestinationFolder = settings.DestinationFolder;
            existing.ExtensionsJson = settings.ExtensionsJson;
            existing.ConcurrentTransfers = settings.ConcurrentTransfers;
            existing.HistoryRetentionDays = settings.HistoryRetentionDays;
            db.AppSettings.Update(existing);
        }

        await db.SaveChangesAsync();

        lock (_lock)
        {
            _current = settings;
        }

        _logger.LogInformation("Configuration saved.");
        ConfigChanged?.Invoke();
        return null;
    }

    /// <summary>
    /// Validates a single folder path for existence and R/W access.
    /// Returns null on success, or an error message on failure.
    /// </summary>
    public static string? ValidateFolderAccess(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Path cannot be empty.";
        }

        if (!Directory.Exists(path))
        {
            return "Folder does not exist. Create it on disk before adding.";
        }

        // Probe R/W by creating and deleting a temp file
        string tempFile = Path.Combine(path, $".vfm_probe_{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempFile, string.Empty);
            File.Delete(tempFile);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "The service does not have read/write access to this folder.";
        }
        catch (IOException ex)
        {
            return $"I/O error accessing folder: {ex.Message}";
        }
    }
}
