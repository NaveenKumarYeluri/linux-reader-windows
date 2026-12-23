using LinuxReader.Core.Settings;

namespace LinuxReader.Tests;

public class BookmarksTests
{
    [Fact]
    public void UserBookmarksState_DeduplicatesCapsAndPersists()
    {
        var state = new UserBookmarksState();

        for (int i = 0; i < 12; i++)
        {
            state.AddRecentImage($@"C:\images\disk-{i}.img");
        }
        Assert.Equal(UserBookmarksState.MaxRecentImages, state.RecentImages.Count);
        Assert.Equal(@"C:\images\disk-11.img", state.RecentImages[0]);

        // Case-insensitive dedup promotes existing entry to front
        state.AddRecentImage(@"c:\IMAGES\disk-5.img");
        Assert.Equal(UserBookmarksState.MaxRecentImages, state.RecentImages.Count);
        Assert.Equal(@"c:\IMAGES\disk-5.img", state.RecentImages[0]);

        // Pinned path normalization & toggle
        Assert.True(state.TogglePinnedPath("etc//nginx/"));
        Assert.True(state.IsPinned("/etc/nginx"));
        Assert.False(state.TogglePinnedPath("/etc/nginx/"));
        Assert.False(state.IsPinned("/etc/nginx"));

        Assert.True(state.TogglePinnedPath("/home"));

        string tempFile = Path.Combine(Path.GetTempPath(), $"lr-bookmarks-{Guid.NewGuid():N}.json");
        try
        {
            UserBookmarksStore.Save(state, tempFile);
            var loaded = UserBookmarksStore.Load(tempFile);

            Assert.Equal(state.RecentImages, loaded.RecentImages);
            Assert.Equal(new[] { "/home" }, loaded.PinnedPaths);

            // Corrupt JSON falls back safely
            File.WriteAllText(tempFile, "{broken");
            var fallback = UserBookmarksStore.Load(tempFile);
            Assert.Empty(fallback.RecentImages);
            Assert.Empty(fallback.PinnedPaths);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
