using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using LinuxReader.Core.IO;
using LinuxReader.Core.Versioning;

namespace LinuxReader.Gui;

/// <summary>
/// Displays application version, runtime diagnostics, layout controls, and GitHub Release update checks.
/// </summary>
public partial class AboutWindow : Window
{
    private readonly Window _ownerWindow;
    private readonly Action _resetWindowLayout;
    private readonly Action<ReleaseUpdateInfo?> _onUpdateChecked;
    private ReleaseUpdateInfo? _latestInfo;
    private CancellationTokenSource? _checkCts;

    public AboutWindow(
        Window ownerWindow,
        ReleaseUpdateInfo? cachedUpdateInfo,
        Action resetWindowLayout,
        Action<ReleaseUpdateInfo?> onUpdateChecked)
    {
        InitializeComponent();

        _ownerWindow = ownerWindow;
        _resetWindowLayout = resetWindowLayout;
        _onUpdateChecked = onUpdateChecked;
        _latestInfo = cachedUpdateInfo;

        PopulateRuntimeDetails();

        if (_latestInfo is not null)
        {
            ApplyUpdateInfoUI(_latestInfo);
        }
    }

    private void PopulateRuntimeDetails()
    {
        string version = WindowStateManager.GetAppVersionDisplay();
        var (distributionMode, exePath) = WindowStateManager.GetDistributionInfo();
        string privilege = DeviceManager.IsAdministrator() ? "Administrator (Raw Drive Access Enabled)" : "Standard User";
        string arch = RuntimeInformation.ProcessArchitecture.ToString();

        Title = $"About Linux File Reader {version}";
        TxtAboutSubtitle.Text = $"{version} • Strict Read-Only Ext2 / Ext3 / Ext4 Access";
        TxtValVersion.Text = version;
        TxtValDistribution.Text = distributionMode;
        TxtValPrivilege.Text = privilege;
        TxtValRuntime.Text = $".NET {Environment.Version} ({arch})";
        TxtValExePath.Text = exePath;
        RefreshDisplayedWindowSize();
    }

    private void RefreshDisplayedWindowSize()
    {
        TxtValWindowSize.Text = $"{Math.Round(_ownerWindow.ActualWidth)} × {Math.Round(_ownerWindow.ActualHeight)} px (saved automatically)";
    }

    private void ApplyUpdateInfoUI(ReleaseUpdateInfo info)
    {
        _latestInfo = info;
        string currentVersion = WindowStateManager.GetAppVersionDisplay();

        if (info.IsUpdateAvailable)
        {
            BadgeUpdateState.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
            TxtUpdateBadge.Text = $"Update: {info.LatestVersionTag}";

            BorderUpdateBanner.Background = new SolidColorBrush(Color.FromRgb(236, 253, 245));
            BorderUpdateBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(110, 231, 183));
            TxtUpdateHeadline.Foreground = new SolidColorBrush(Color.FromRgb(6, 95, 70));
            TxtUpdateHeadline.Text = $"New release available: {info.LatestVersionTag} (you are running {currentVersion})";

            string publishedText = info.PublishedAt.HasValue
                ? $" • Published {info.PublishedAt.Value.ToLocalTime():yyyy-MM-dd}"
                : string.Empty;
            TxtUpdateDetails.Text = $"{info.ReleaseName}{publishedText}";
            BtnDownloadRelease.Content = $"⬇️ Download {info.LatestVersionTag}";
            BtnDownloadRelease.Visibility = Visibility.Visible;
        }
        else
        {
            BadgeUpdateState.Background = new SolidColorBrush(Color.FromRgb(30, 58, 138));
            TxtUpdateBadge.Text = "Up to Date";

            BorderUpdateBanner.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
            BorderUpdateBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(191, 219, 254));
            TxtUpdateHeadline.Foreground = new SolidColorBrush(Color.FromRgb(30, 58, 138));
            TxtUpdateHeadline.Text = $"You are up to date ({currentVersion}).";
            TxtUpdateDetails.Text = $"Latest published release on GitHub: {info.LatestVersionTag}";
            BtnDownloadRelease.Visibility = Visibility.Collapsed;
        }
    }

    private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        _checkCts?.Cancel();
        _checkCts?.Dispose();
        _checkCts = new CancellationTokenSource();
        CancellationToken ct = _checkCts.Token;

        BtnCheckUpdates.IsEnabled = false;
        BtnCheckUpdates.Content = "Checking...";
        BtnDownloadRelease.Visibility = Visibility.Collapsed;
        TxtUpdateHeadline.Text = "Checking GitHub Releases...";
        TxtUpdateDetails.Text = "Querying latest release metadata from GitHub...";

        try
        {
            string version = WindowStateManager.GetAppVersionDisplay();
            ReleaseUpdateCheckResult result = await AppUpdateChecker.CheckLatestReleaseAsync(version, cancellationToken: ct);
            if (ct.IsCancellationRequested)
                return;

            if (result.Succeeded && result.Info is not null)
            {
                ApplyUpdateInfoUI(result.Info);
                _onUpdateChecked(result.Info);
            }
            else
            {
                BadgeUpdateState.Background = new SolidColorBrush(Color.FromRgb(120, 53, 15));
                TxtUpdateBadge.Text = "Check Failed";

                BorderUpdateBanner.Background = new SolidColorBrush(Color.FromRgb(255, 251, 235));
                BorderUpdateBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(253, 230, 138));
                TxtUpdateHeadline.Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14));
                TxtUpdateHeadline.Text = "Could not check for updates right now.";
                TxtUpdateDetails.Text = result.ErrorMessage ?? "Check your internet connection or open the GitHub Releases page manually.";
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                BtnCheckUpdates.IsEnabled = true;
                BtnCheckUpdates.Content = "🔄 Check for Updates";
            }
        }
    }

    private void BtnDownloadRelease_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl(_latestInfo?.ReleaseUrl ?? AppUpdateChecker.ReleasesPageUrl);
    }

    private void BtnOpenReleases_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl(AppUpdateChecker.ReleasesPageUrl);
    }

    private void BtnAboutResetWindow_Click(object sender, RoutedEventArgs e)
    {
        _resetWindowLayout();
        RefreshDisplayedWindowSize();
    }

    private void BtnCloseAbout_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _checkCts?.Cancel();
        _checkCts?.Dispose();
        _checkCts = null;
        base.OnClosed(e);
    }

    private void OpenExternalUrl(string candidateUrl)
    {
        string safeUrl = AppUpdateChecker.SanitizeGitHubReleaseUrl(candidateUrl);
        try
        {
            Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open browser:\n{ex.Message}", "Open URL Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
