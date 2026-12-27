using System.IO;
using System.Text.Json;
using MarantzDesktopControl.Models;

namespace MarantzDesktopControl.Services;

public sealed class RadioFavoritesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly string _lastPlayedPath;

    public RadioFavoritesStore()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string folder = Path.Combine(appData, "MarantzDesktopControl");
        Directory.CreateDirectory(folder);
        _filePath = Path.Combine(folder, "radio-favorites.json");
        _lastPlayedPath = Path.Combine(folder, "last-radio.json");
    }

    public async Task<StreamingItem?> LoadLastPlayedAsync()
    {
        if (!File.Exists(_lastPlayedPath))
        {
            return null;
        }

        try
        {
            string json = await File.ReadAllTextAsync(_lastPlayedPath);
            return JsonSerializer.Deserialize<StreamingItem>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveLastPlayedAsync(StreamingItem station)
    {
        string json = JsonSerializer.Serialize(station, JsonOptions);
        await File.WriteAllTextAsync(_lastPlayedPath, json);
    }

    public async Task<List<StreamingItem>> LoadAsync()
    {
        if (!File.Exists(_filePath))
        {
            return [];
        }

        try
        {
            string json = await File.ReadAllTextAsync(_filePath);
            return JsonSerializer.Deserialize<List<StreamingItem>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task SaveAsync(IReadOnlyList<StreamingItem> favorites)
    {
        string json = JsonSerializer.Serialize(favorites, JsonOptions);
        await File.WriteAllTextAsync(_filePath, json);
    }
}
