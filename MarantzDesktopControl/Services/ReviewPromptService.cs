using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Windows.Services.Store;

namespace MarantzDesktopControl.Services;

public sealed class ReviewPromptService
{
    private const string StoreProductId = "9PN49R9X5FM5";
    private const int MinimumSuccessfulSessions = 5;
    private const int SnoozeDays = 14;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _statePath;
    private ReviewPromptState _state;
    private bool _sessionRecorded;

    public ReviewPromptService()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MarantzDesktopControl");
        Directory.CreateDirectory(folder);
        _statePath = Path.Combine(folder, "review-prompt.json");
        _state = LoadState();
    }

    /// <summary>
    /// Records one healthy, connected session per app launch.
    /// Returns true if the subtle in-app review banner should now be displayed.
    /// </summary>
    public bool RecordHealthySessionAndShouldPrompt()
    {
        if (!_sessionRecorded)
        {
            _sessionRecorded = true;
            _state.SuccessfulSessions++;
            SaveState();
        }

        return ShouldShowPrompt();
    }

    public bool ShouldShowPrompt()
    {
        if (_state.HasRated || _state.DismissedForever)
        {
            return false;
        }

        if (_state.SuccessfulSessions < MinimumSuccessfulSessions)
        {
            return false;
        }

        if (_state.SnoozeUntilUtc.HasValue && DateTimeOffset.UtcNow < _state.SnoozeUntilUtc.Value)
        {
            return false;
        }

        return true;
    }

    public void Snooze()
    {
        _state.SnoozeUntilUtc = DateTimeOffset.UtcNow.AddDays(SnoozeDays);
        SaveState();
    }

    public void DismissForever()
    {
        _state.DismissedForever = true;
        SaveState();
    }

    public async Task<bool> RequestReviewAsync(IntPtr windowHandle)
    {
        try
        {
            StoreContext context = StoreContext.GetDefault();
            if (windowHandle != IntPtr.Zero)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(context, windowHandle);
            }

            StoreRateAndReviewResult result = await context.RequestRateAndReviewAppAsync();
            if (result.Status == StoreRateAndReviewStatus.Succeeded)
            {
                _state.HasRated = true;
                SaveState();
                return true;
            }

            if (result.Status == StoreRateAndReviewStatus.CanceledByUser)
            {
                Snooze();
                return false;
            }
        }
        catch
        {
            // Fall through to Store URI fallback when unpackaged or Store dialog unavailable.
        }

        try
        {
            Process.Start(new ProcessStartInfo($"ms-windows-store://review/?ProductId={StoreProductId}")
            {
                UseShellExecute = true
            });
            _state.HasRated = true;
            SaveState();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private ReviewPromptState LoadState()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                string json = File.ReadAllText(_statePath);
                ReviewPromptState? parsed = JsonSerializer.Deserialize<ReviewPromptState>(json);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Corrupt/unreadable state file — start fresh silently.
        }

        return new ReviewPromptState();
    }

    private void SaveState()
    {
        try
        {
            string json = JsonSerializer.Serialize(_state, JsonOptions);
            File.WriteAllText(_statePath, json);
        }
        catch
        {
            // Never interrupt app usage if disk write fails.
        }
    }

    private sealed class ReviewPromptState
    {
        public int SuccessfulSessions { get; set; }
        public bool HasRated { get; set; }
        public bool DismissedForever { get; set; }
        public DateTimeOffset? SnoozeUntilUtc { get; set; }
    }
}
