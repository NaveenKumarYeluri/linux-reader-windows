using System.Text.Json;
using LinuxReader.Core.Ext4;

namespace LinuxReader.Core.Settings;

/// <summary>
/// Stores recently opened disk image paths and pinned Linux directory bookmarks.
/// </summary>
public sealed class UserBookmarksState
{
    public const int MaxRecentImages = 10;
    public const int MaxPinnedPaths = 20;

    public List<string> RecentImages { get; set; } = new();
    public List<string> PinnedPaths { get; set; } = new();

    /// <summary>
    /// Adds or promotes an image path to the front of <see cref="RecentImages"/>, deduplicated case-insensitively.
    /// </summary>
    public void AddRecentImage(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return;

        string trimmed = imagePath.Trim();
        RecentImages.RemoveAll(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase));
        RecentImages.Insert(0, trimmed);

        if (RecentImages.Count > MaxRecentImages)
            RecentImages.RemoveRange(MaxRecentImages, RecentImages.Count - MaxRecentImages);
    }

    /// <summary>
    /// Returns true if the normalized Linux path is currently pinned.
    /// </summary>
    public bool IsPinned(string? linuxPath)
    {
        string normalized = Ext4ItemSorter.NormalizeLinuxPath(linuxPath);
        return PinnedPaths.Any(p => string.Equals(p, normalized, StringComparison.Ordinal));
    }

    /// <summary>
    /// Toggles a Linux path in <see cref="PinnedPaths"/> and returns whether it is now pinned.
    /// </summary>
    public bool TogglePinnedPath(string? linuxPath)
    {
        string normalized = Ext4ItemSorter.NormalizeLinuxPath(linuxPath);
        int existingIndex = PinnedPaths.FindIndex(p => string.Equals(p, normalized, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            PinnedPaths.RemoveAt(existingIndex);
            return false;
        }

        PinnedPaths.Insert(0, normalized);
        if (PinnedPaths.Count > MaxPinnedPaths)
            PinnedPaths.RemoveRange(MaxPinnedPaths, PinnedPaths.Count - MaxPinnedPaths);

        return true;
    }

    /// <summary>
    /// Removes a pinned Linux path if present.
    /// </summary>
    public bool RemovePinnedPath(string? linuxPath)
    {
        string normalized = Ext4ItemSorter.NormalizeLinuxPath(linuxPath);
        return PinnedPaths.RemoveAll(p => string.Equals(p, normalized, StringComparison.Ordinal)) > 0;
    }
}

/// <summary>
/// Reads and writes <see cref="UserBookmarksState"/> as JSON safely without throwing on corrupt files.
/// </summary>
public static class UserBookmarksStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinuxReader",
        "bookmarks.json");

    public static UserBookmarksState Load(string? filePath = null)
    {
        string path = filePath ?? DefaultFilePath;
        try
        {
            if (!File.Exists(path))
                return new UserBookmarksState();

            string json = File.ReadAllText(path);
            var state = JsonSerializer.Deserialize<UserBookmarksState>(json, JsonOptions);
            if (state == null)
                return new UserBookmarksState();

            state.RecentImages ??= new List<string>();
            state.PinnedPaths ??= new List<string>();
            return state;
        }
        catch
        {
            return new UserBookmarksState();
        }
    }

    public static void Save(UserBookmarksState state, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        string path = filePath ?? DefaultFilePath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(path, json);
    }
}
