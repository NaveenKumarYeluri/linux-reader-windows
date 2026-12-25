using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using LinuxReader.Core.Ext4;
using LinuxReader.Core.IO;
using LinuxReader.Core.Partitions;
using LinuxReader.Core.Settings;
using LinuxReader.Core.Versioning;
using LinuxReader.Gui.DragDrop;
using Microsoft.Win32;

namespace LinuxReader.Gui;

public partial class MainWindow : Window
{
    private DiskStreamLease? _activeDiskLease;
    private PartitionSession? _activePartitionSession;
    private Ext4FileSystem? ActiveFileSystem => _activePartitionSession?.FileSystem;

    private List<Ext4Item> _currentFolderItems = new();
    private IReadOnlyList<Ext4Item>? _activeSearchOverride;
    private Ext4SortColumn _sortColumn = Ext4SortColumn.Name;
    private bool _sortAscending = true;
    private string _currentDirectoryPath = "/";
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _hashCts;
    private ReleaseUpdateInfo? _latestUpdateInfo;
    private readonly UserBookmarksState _bookmarks = UserBookmarksStore.Load();
    private Ext4Item? _selectedItem;
    private string? _cachedTextPreview;
    private string? _cachedHexPreview;
    private BitmapImage? _cachedImagePreview;

    private Point _fileDragStartPoint;
    private bool _isFileDragCandidate;
    private ListViewItem? _deferredFileSelectionItem;

    private Point _treeDragStartPoint;
    private bool _isTreeDragCandidate;
    private TreeViewItem? _treeDragItem;

    private bool _isInternalDragInProgress;
    private int _activeAsyncTransfers;

    public class SourceItem
    {
        public string DisplayName { get; init; } = string.Empty;
        public string PathOrDevice { get; init; } = string.Empty;
        public PartitionInfo? Partition { get; init; }
        public bool IsImage { get; init; }
        public bool IsAccessible { get; init; } = true;
    }

    public class DisplayFileItem
    {
        public string Name { get; init; } = string.Empty;
        public string FormattedSize { get; init; } = string.Empty;
        public string Permissions { get; init; } = string.Empty;
        public string ModifiedFormatted { get; init; } = string.Empty;
        public string FileTypeName { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public Ext4Item SourceItem { get; init; } = null!;
    }

    public MainWindow()
    {
        InitializeComponent();
        UpdateVersionInfoUI();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var savedState = WindowStateManager.LoadState();
        WindowStateManager.ApplyInitialBounds(this, savedState, ApplyPaneWidths);
    }

    private void ApplyPaneWidths(double leftWidth, double rightWidth)
    {
        ColLeftPane.Width = new GridLength(leftWidth, GridUnitType.Pixel);
        ColRightPane.Width = new GridLength(rightWidth, GridUnitType.Pixel);
    }

    private void UpdateVersionInfoUI()
    {
        string version = WindowStateManager.GetAppVersionDisplay();
        Title = $"Linux File Reader for Windows {version} (Strict Read-Only)";
        TxtHeaderSubtitle.Text = $"{version} • Safe, Direct, Non-Destructive Ext2/Ext3/Ext4 Access";
        BtnVersionInfo.Content = $"ℹ️ {version}";
    }

    private void BtnResetWindow_Click(object sender, RoutedEventArgs e)
    {
        ResetWindowLayout();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.D0 || e.Key == Key.NumPad0)
            {
                ResetWindowLayout();
                e.Handled = true;
            }
            else if (e.Key == Key.L)
            {
                EnterPathEditMode();
                e.Handled = true;
            }
            else if (e.Key == Key.C && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
            {
                if (IsFocusInside(LstFiles) || IsFocusInside(DirTreeView))
                {
                    _ = CopySelectionToWindowsClipboardAsync();
                    e.Handled = true;
                }
            }
        }
    }

    private static bool IsFocusInside(DependencyObject container)
    {
        if (Keyboard.FocusedElement is not DependencyObject focused) return false;
        return focused == container || FindAncestor<DependencyObject>(focused, d => d == container) != null;
    }

    private static T? FindAncestor<T>(DependencyObject? current, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match && (predicate == null || predicate(match)))
            {
                return match;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void BtnEditPath_Click(object sender, RoutedEventArgs e)
    {
        EnterPathEditMode();
    }

    private void BreadcrumbScroll_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Only switch to edit mode when clicking empty area beyond breadcrumb buttons
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) == null && ActiveFileSystem != null)
        {
            EnterPathEditMode();
            e.Handled = true;
        }
    }

    private void EnterPathEditMode()
    {
        if (ActiveFileSystem == null) return;
        TxtPathInput.Text = _currentDirectoryPath;
        BreadcrumbScroll.Visibility = Visibility.Collapsed;
        TxtPathInput.Visibility = Visibility.Visible;
        TxtPathInput.Focus();
        TxtPathInput.SelectAll();
    }

    private void ExitPathEditMode()
    {
        TxtPathInput.Visibility = Visibility.Collapsed;
        BreadcrumbScroll.Visibility = Visibility.Visible;
    }

    private void TxtPathInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateToEnteredPath(TxtPathInput.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ExitPathEditMode();
            e.Handled = true;
        }
    }

    private void TxtPathInput_LostFocus(object sender, RoutedEventArgs e)
    {
        ExitPathEditMode();
    }

    private void NavigateToEnteredPath(string rawPath)
    {
        if (ActiveFileSystem == null) return;

        string normalized = Ext4ItemSorter.NormalizeLinuxPath(rawPath);
        try
        {
            var inode = ActiveFileSystem.ResolvePath(normalized);
            if (inode == null)
            {
                TxtStatus.Text = $"Path not found: {normalized}";
                TxtPathInput.SelectAll();
                return;
            }

            if (inode.IsDirectory)
            {
                ExitPathEditMode();
                LoadDirectory(normalized);
                TxtStatus.Text = $"Opened {normalized}";
                return;
            }

            int lastSlash = normalized.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? normalized[..lastSlash] : "/";
            string targetName = normalized[(lastSlash + 1)..];

            ExitPathEditMode();
            LoadDirectory(parentDir);

            if (LstFiles.ItemsSource is IEnumerable<DisplayFileItem> displayed)
            {
                var match = displayed.FirstOrDefault(d => string.Equals(d.SourceItem.Name, targetName, StringComparison.Ordinal));
                if (match != null)
                {
                    LstFiles.SelectedItem = match;
                    LstFiles.ScrollIntoView(match);
                    LstFiles.Focus();
                }
            }
            TxtStatus.Text = $"Navigated to {normalized}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Navigation error for '{normalized}': {ex.Message}";
        }
    }

    private void ResetWindowLayout()
    {
        WindowStateManager.ResetToDefaultBounds(this, ApplyPaneWidths);
        TxtStatus.Text = $"Window size and layout reset to default ({Math.Round(Width)}×{Math.Round(Height)}).";
    }

    private void BtnVersionInfo_Click(object sender, RoutedEventArgs e)
    {
        var aboutWindow = new AboutWindow(
            this,
            _latestUpdateInfo,
            ResetWindowLayout,
            ApplyDiscoveredUpdateInfo)
        {
            Owner = this
        };
        aboutWindow.ShowDialog();
    }

    private void ApplyDiscoveredUpdateInfo(ReleaseUpdateInfo? info)
    {
        _latestUpdateInfo = info;
        if (info is not { IsUpdateAvailable: true })
            return;

        string currentVersion = WindowStateManager.GetAppVersionDisplay();
        BtnVersionInfo.Content = $"⬆️ {info.LatestVersionTag}";
        BtnVersionInfo.Background = new SolidColorBrush(Color.FromRgb(236, 253, 245));
        BtnVersionInfo.Foreground = new SolidColorBrush(Color.FromRgb(4, 120, 87));
        BtnVersionInfo.BorderBrush = new SolidColorBrush(Color.FromRgb(110, 231, 183));
        BtnVersionInfo.ToolTip = $"Update available: {info.LatestVersionTag} (current {currentVersion}). Click for About & Updates.";
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            string version = WindowStateManager.GetAppVersionDisplay();
            ReleaseUpdateCheckResult result = await AppUpdateChecker.CheckLatestReleaseAsync(version).ConfigureAwait(false);
            if (!result.Succeeded || result.Info is null)
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (IsLoaded)
                {
                    ApplyDiscoveredUpdateInfo(result.Info);
                }
            });
        }
        catch
        {
            // Startup update checks stay silent when offline or blocked.
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateAdminStatusUI();
        _ = Task.Run(CleanupOldClipboardStaging);
        _ = CheckForUpdatesInBackgroundAsync();

        if (DeviceManager.IsAdministrator())
        {
            // Administrator mode detected: automatically scan physical hard drives on startup
            ScanPhysicalDrives(autoSelectFirstLinux: true);
        }
        else
        {
            TxtStatus.Text = "Running as Standard User. Raw physical drives require Administrator rights to inspect. Click 'Scan Hard Drives' to elevate or 'Open Disk Image'.";
        }
    }

    private void UpdateAdminStatusUI()
    {
        bool isAdmin = DeviceManager.IsAdministrator();
        if (isAdmin)
        {
            BadgeAdminStatus.Background = new SolidColorBrush(Color.FromRgb(6, 95, 70));
            TxtAdminIcon.Text = "🛡️";
            TxtAdminStatus.Text = "ADMINISTRATOR MODE";
            TxtAdminStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            BtnElevate.Visibility = Visibility.Collapsed;
        }
        else
        {
            BadgeAdminStatus.Background = new SolidColorBrush(Color.FromRgb(120, 53, 15));
            TxtAdminIcon.Text = "⚠️";
            TxtAdminStatus.Text = "STANDARD USER";
            TxtAdminStatus.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            BtnElevate.Visibility = Visibility.Visible;
        }
    }

    private void BtnElevate_Click(object sender, RoutedEventArgs e)
    {
        RestartAsAdministrator();
    }

    private void RestartAsAdministrator()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                exePath = Environment.GetCommandLineArgs()[0];
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };

            Process.Start(startInfo);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not restart application with elevated privileges: {ex.Message}",
                "Elevation Notice", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnScanDrives_Click(object sender, RoutedEventArgs e)
    {
        if (!DeviceManager.IsAdministrator())
        {
            var result = MessageBox.Show(
                "Accessing physical hard drives directly requires Administrator privileges.\n\nWould you like to restart Linux Reader as Administrator now?",
                "Administrator Rights Required",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                RestartAsAdministrator();
                return;
            }
        }

        ScanPhysicalDrives(autoSelectFirstLinux: true);
    }

    private void ScanPhysicalDrives(bool autoSelectFirstLinux)
    {
        try
        {
            TxtStatus.Text = "Scanning physical hard drives in strict read-only mode...";
            var drives = DeviceManager.GetPhysicalDrives();

            if (drives.Count == 0)
            {
                TxtStatus.Text = "No physical drives detected.";
                MessageBox.Show(
                    "No physical drives detected on this machine.\nTip: You can open disk image files (.img, .iso, .ext4) directly.",
                    "Scan Hard Drives", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var sourceList = new List<SourceItem>();
            int firstLinuxIndex = -1;

            foreach (var drive in drives)
            {
                if (!drive.IsAccessible)
                {
                    sourceList.Add(new SourceItem
                    {
                        DisplayName = $"🔒 {drive.FriendlyName} ({drive.FormattedSize}) [Requires Admin]",
                        PathOrDevice = drive.DevicePath,
                        IsImage = false,
                        Partition = null,
                        IsAccessible = false
                    });
                    continue;
                }

                try
                {
                    using var probeStream = SafeDiskStream.OpenPhysicalDrive(drive.DevicePath, drive.SizeBytes);
                    var partitions = PartitionScanner.Scan(probeStream);

                    if (partitions.Count == 0)
                    {
                        sourceList.Add(new SourceItem
                        {
                            DisplayName = $"💾 {drive.FriendlyName} ({drive.FormattedSize}) [No recognized partitions]",
                            PathOrDevice = drive.DevicePath,
                            IsImage = false,
                            Partition = null,
                            IsAccessible = true
                        });
                    }
                    else
                    {
                        foreach (var p in partitions)
                        {
                            string linuxBadge = p.IsLinux ? " 🐧 [Linux Ext4]" : "";
                            sourceList.Add(new SourceItem
                            {
                                DisplayName = $"💾 {drive.FriendlyName} - Part {p.PartitionIndex}: {p.Name} ({p.FormattedSize}){linuxBadge}",
                                PathOrDevice = drive.DevicePath,
                                Partition = p,
                                IsImage = false,
                                IsAccessible = true
                            });

                            if (firstLinuxIndex == -1 && p.IsLinux)
                            {
                                firstLinuxIndex = sourceList.Count - 1;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    sourceList.Add(new SourceItem
                    {
                        DisplayName = $"⚠️ {drive.FriendlyName} - [Error reading partitions: {ex.Message}]",
                        PathOrDevice = drive.DevicePath,
                        IsImage = false,
                        Partition = null,
                        IsAccessible = false
                    });
                }
            }

            if (sourceList.Count == 0)
            {
                TxtStatus.Text = "No readable partitions found.";
                return;
            }

            CmbSources.ItemsSource = sourceList;

            if (autoSelectFirstLinux && firstLinuxIndex >= 0)
            {
                CmbSources.SelectedIndex = firstLinuxIndex;
                TxtStatus.Text = $"Detected {drives.Count} drive(s). Automatically mounted Linux partition.";
            }
            else
            {
                CmbSources.SelectedIndex = 0;
                TxtStatus.Text = $"Detected {drives.Count} drive(s) with {sourceList.Count} source partition(s).";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to scan physical drives: {ex.Message}", "Scan Error", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = $"Scan failed: {ex.Message}";
        }
    }

    private void BtnOpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Linux Disk Image or Partition File",
            Filter = "Disk Images (*.img;*.raw;*.iso;*.ext4;*.vhd;*.bin)|*.img;*.raw;*.iso;*.ext4;*.vhd;*.bin|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            LoadDiskSource(dialog.FileName, isImage: true);
        }
    }

    private void LoadDiskSource(string sourcePath, bool isImage)
    {
        try
        {
            CleanUpResources();
            string fileName = Path.GetFileName(sourcePath);
            TxtStatus.Text = $"Opening {fileName} in strict read-only mode...";

            using var probeStream = isImage
                ? SafeDiskStream.OpenFileImage(sourcePath)
                : SafeDiskStream.OpenPhysicalDrive(sourcePath);

            var partitions = PartitionScanner.Scan(probeStream);
            var sourceList = new List<SourceItem>();

            if (isImage && partitions.Count > 0)
            {
                _bookmarks.AddRecentImage(sourcePath);
                SaveBookmarksSafe();
            }

            if (partitions.Count == 0)
            {
                MessageBox.Show("No GPT, MBR, or Ext4 partitions found on the selected target.", "Notice", MessageBoxButton.OK, MessageBoxImage.Information);
                TxtStatus.Text = "No valid partitions detected.";
                return;
            }

            int bestLinuxIndex = -1;
            for (int i = 0; i < partitions.Count; i++)
            {
                var p = partitions[i];
                string linuxBadge = p.IsLinux ? " 🐧 [Linux Ext4]" : "";
                sourceList.Add(new SourceItem
                {
                    DisplayName = $"📂 {fileName} - Part {p.PartitionIndex}: {p.Name} ({p.FormattedSize}){linuxBadge}",
                    PathOrDevice = sourcePath,
                    Partition = p,
                    IsImage = isImage,
                    IsAccessible = true
                });

                if (bestLinuxIndex == -1 && p.IsLinux)
                {
                    bestLinuxIndex = i;
                }
            }

            CmbSources.ItemsSource = sourceList;
            CmbSources.SelectedIndex = bestLinuxIndex >= 0 ? bestLinuxIndex : 0;
            TxtStatus.Text = $"Loaded {sourceList.Count} partition(s) from {fileName}. Ready.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open source: {ex.Message}", "Read Error", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = $"Error: {ex.Message}";
        }
    }

    private void CmbSources_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbSources.SelectedItem is not SourceItem item)
        {
            return;
        }

        if (!item.IsAccessible || item.Partition == null)
        {
            CleanUpResources();
            DirTreeView.Items.Clear();
            LstFiles.ItemsSource = null;
            TxtStatus.Text = item.Partition == null
                ? "Selected item has no readable filesystem partition."
                : "Selected source is not accessible (Administrator privileges required).";
            TxtPreview.Text = "// Select an accessible Linux Ext4 partition to inspect files...";
            return;
        }

        try
        {
            var p = item.Partition;
            TxtStatus.Text = $"Mounting partition {p.PartitionIndex} ({p.Name}) in read-only mode...";

            var diskLease = EnsureActiveDiskLease(item);
            SubStream? partStream = null;
            Ext4FileSystem? fs = null;
            PartitionSession? newSession = null;
            try
            {
                partStream = new SubStream(diskLease.Stream, p.StartOffset, p.Length, leaveOpen: true);
                fs = Ext4FileSystem.Open(partStream);
                newSession = new PartitionSession(diskLease, partStream, fs);
            }
            catch
            {
                if (newSession != null)
                {
                    newSession.Release();
                }
                else
                {
                    fs?.Dispose();
                    partStream?.Dispose();
                }
                throw;
            }

            var previousSession = _activePartitionSession;
            _activePartitionSession = newSession;
            previousSession?.Release();

            // Populate root directory tree
            PopulateRootTree();
            LoadDirectory("/");

            string volName = string.IsNullOrWhiteSpace(fs.Superblock.VolumeName)
                ? "<unnamed>"
                : fs.Superblock.VolumeName;
            TxtStatus.Text = $"Mounted Ext4 volume: '{volName}' (Block size: {fs.BlockSize} B). Strict Read-Only.";
        }
        catch (Exception ex)
        {
            _activePartitionSession?.Release();
            _activePartitionSession = null;
            _currentFolderItems.Clear();
            TxtStatus.Text = $"Partition mount notice: {ex.Message}";
            DirTreeView.Items.Clear();
            LstFiles.ItemsSource = null;
            PanelBreadcrumbs.Children.Clear();
            ClearSelection();
            TxtPreview.Text = $"[Partition {item.Partition.PartitionIndex}: {item.Partition.FileSystemType}]\nThis partition does not contain a supported Ext2/Ext3/Ext4 filesystem.\n\nTip: Select a partition with the 🐧 [Linux Ext4] badge to browse files.";
        }
    }

    private DiskStreamLease EnsureActiveDiskLease(SourceItem item)
    {
        if (_activeDiskLease != null && _activeDiskLease.DevicePath == item.PathOrDevice)
        {
            return _activeDiskLease;
        }

        _activeDiskLease?.Release();
        Stream rawStream = item.IsImage
            ? SafeDiskStream.OpenFileImage(item.PathOrDevice)
            : SafeDiskStream.OpenPhysicalDrive(item.PathOrDevice);
        _activeDiskLease = new DiskStreamLease(item.PathOrDevice, rawStream);
        return _activeDiskLease;
    }

    private void PopulateRootTree()
    {
        DirTreeView.Items.Clear();
        var rootNode = new TreeViewItem
        {
            Header = "📁 / (Root)",
            Tag = "/"
        };

        // Add dummy child for lazy loading
        rootNode.Items.Add(new TreeViewItem { Header = "Loading..." });
        rootNode.Expanded += TreeNode_Expanded;

        DirTreeView.Items.Add(rootNode);
        rootNode.IsExpanded = true;
    }

    private void TreeNode_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem item || ActiveFileSystem == null) return;
        if (item.Items.Count == 1 && item.Items[0] is TreeViewItem dummy && dummy.Header?.ToString() == "Loading...")
        {
            item.Items.Clear();
            string path = item.Tag as string ?? "/";

            try
            {
                var children = ActiveFileSystem.ListDirectory(path);
                foreach (var child in children.Where(c => c.IsDirectory))
                {
                    var childNode = new TreeViewItem
                    {
                        Header = $"📁 {child.Name}",
                        Tag = child.FullPath
                    };
                    childNode.Items.Add(new TreeViewItem { Header = "Loading..." });
                    childNode.Expanded += TreeNode_Expanded;
                    item.Items.Add(childNode);
                }
            }
            catch
            {
                // Ignore folder read issues
            }
        }
    }

    private void DirTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DirTreeView.SelectedItem is TreeViewItem item && item.Tag is string path)
        {
            LoadDirectory(path);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (_isInternalDragInProgress)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isInternalDragInProgress)
        {
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 && File.Exists(files[0]))
            {
                LoadDiskSource(files[0], isImage: true);
            }
        }
    }

    private void LoadDirectory(string path)
    {
        if (ActiveFileSystem == null) return;

        try
        {
            CancelPendingSearch();
            _currentDirectoryPath = string.IsNullOrWhiteSpace(path) ? "/" : path;
            UpdateBreadcrumbs(_currentDirectoryPath);
            UpdatePinButtonUI();
            _currentFolderItems = ActiveFileSystem.ListDirectory(_currentDirectoryPath);

            RefreshFileListing();
            ClearSelection();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Error reading directory '{path}': {ex.Message}";
        }
    }

    private void UpdateBreadcrumbs(string path)
    {
        PanelBreadcrumbs.Children.Clear();

        var rootBtn = new Button
        {
            Content = "📁 /",
            Padding = new Thickness(4, 2, 4, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontWeight = path == "/" ? FontWeights.Bold : FontWeights.Normal,
            Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
            Tag = "/"
        };
        rootBtn.Click += (s, e) => LoadDirectory("/");
        PanelBreadcrumbs.Children.Add(rootBtn);

        if (path == "/" || string.IsNullOrWhiteSpace(path)) return;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string accumPath = "";

        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            accumPath += "/" + seg;
            string target = accumPath;
            bool isLast = (i == segments.Length - 1);

            var sep = new TextBlock
            {
                Text = " › ",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 2, 0)
            };
            PanelBreadcrumbs.Children.Add(sep);

            var segBtn = new Button
            {
                Content = seg,
                Padding = new Thickness(4, 2, 4, 2),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontWeight = isLast ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isLast 
                    ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) 
                    : new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                Tag = target
            };
            segBtn.Click += (s, e) => LoadDirectory(target);
            PanelBreadcrumbs.Children.Add(segBtn);
        }
    }

    private static string GetFileIcon(Ext4Item item)
    {
        if (item.IsDirectory) return "📁 ";
        if (item.IsSymlink) return "🔗 ";

        string ext = Path.GetExtension(item.Name).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".ico" or ".svg" or ".webp" => "🖼️ ",
            ".sh" or ".bash" or ".py" or ".js" or ".ts" or ".c" or ".cpp" or ".h" or ".rs" or ".go" or ".java" or ".cs" or ".pl" or ".php" => "⚡ ",
            ".conf" or ".cfg" or ".ini" or ".yaml" or ".yml" or ".json" or ".toml" or ".xml" or ".service" or ".desktop" => "⚙️ ",
            ".tar" or ".gz" or ".xz" or ".bz2" or ".zip" or ".deb" or ".rpm" or ".7z" or ".tgz" or ".iso" => "📦 ",
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => "🎵 ",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "🎬 ",
            ".so" or ".bin" or ".elf" or ".o" or ".dll" or ".exe" => "💿 ",
            ".log" => "📜 ",
            _ => "📄 "
        };
    }

    private void LstFiles_ColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader header || header.Tag is not string colKey)
        {
            return;
        }

        if (!Enum.TryParse<Ext4SortColumn>(colKey, out var clickedColumn))
        {
            return;
        }

        if (_sortColumn == clickedColumn)
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortColumn = clickedColumn;
            _sortAscending = clickedColumn != Ext4SortColumn.Size && clickedColumn != Ext4SortColumn.Modified;
        }

        UpdateColumnHeaderSortIndicators();
        ApplyFilter(_activeSearchOverride);
    }

    private void UpdateColumnHeaderSortIndicators()
    {
        var headers = new (GridViewColumnHeader Header, Ext4SortColumn Column, string Label)[]
        {
            (ColHdrName, Ext4SortColumn.Name, "Name"),
            (ColHdrSize, Ext4SortColumn.Size, "Size"),
            (ColHdrPermissions, Ext4SortColumn.Permissions, "Permissions"),
            (ColHdrModified, Ext4SortColumn.Modified, "Modified"),
            (ColHdrType, Ext4SortColumn.Type, "Type")
        };

        foreach (var (header, col, label) in headers)
        {
            header.Content = col == _sortColumn
                ? $"{label} {(_sortAscending ? "▲" : "▼")}"
                : label;
        }
    }

    private void ApplyFilter(IReadOnlyList<Ext4Item>? overrideItems = null)
    {
        _activeSearchOverride = overrideItems;

        IEnumerable<Ext4Item> source;
        if (overrideItems != null)
        {
            source = overrideItems;
        }
        else
        {
            string query = TxtSearch.Text.Trim();
            source = string.IsNullOrEmpty(query)
                ? _currentFolderItems
                : _currentFolderItems.Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var sorted = Ext4ItemSorter.Sort(source, _sortColumn, _sortAscending);

        var displayItems = sorted.Select(i => new DisplayFileItem
        {
            Name = GetFileIcon(i) + i.Name,
            FormattedSize = i.FormattedSize,
            Permissions = i.Permissions,
            ModifiedFormatted = i.ModifiedTime.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
            FileTypeName = i.FileTypeName,
            FullPath = i.FullPath,
            SourceItem = i
        }).ToList();

        LstFiles.ItemsSource = displayItems;
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshFileListing();
    }

    private void ChkSearchSubfolders_Changed(object sender, RoutedEventArgs e)
    {
        RefreshFileListing();
    }

    private void CancelPendingSearch()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
    }

    private async void RefreshFileListing()
    {
        CancelPendingSearch();

        string query = TxtSearch.Text.Trim();
        bool recursive = ChkSearchSubfolders.IsChecked == true;

        if (!recursive || string.IsNullOrEmpty(query) || _activePartitionSession == null)
        {
            ApplyFilter();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        CancellationToken token = cts.Token;
        var session = _activePartitionSession;
        string searchBase = _currentDirectoryPath;

        try
        {
            await Task.Delay(200, token);
            TxtStatus.Text = $"Searching '{query}' in subfolders under {searchBase}...";

            const int maxSearchResults = 2000;
            List<Ext4Item> matches = await Task.Run(() =>
            {
                using var lease = session.AcquireLease();
                return session.FileSystem.Search(searchBase, query, recursive: true, maxSearchResults, token);
            }, token);

            if (token.IsCancellationRequested || session != _activePartitionSession)
            {
                return;
            }

            ApplyFilter(matches);
            TxtStatus.Text = matches.Count >= maxSearchResults
                ? $"Showing first {maxSearchResults:N0} matches for '{query}' under {searchBase}."
                : $"Found {matches.Count:N0} match(es) for '{query}' under {searchBase}.";
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search query or directory change
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Search failed: {ex.Message}";
        }
    }

    private void LstFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selectedItems = LstFiles.SelectedItems.OfType<DisplayFileItem>().Select(d => d.SourceItem).ToList();

        if (selectedItems.Count == 1)
        {
            _selectedItem = selectedItems[0];
            UpdateDetailsPane(_selectedItem);
            BtnExport.IsEnabled = true;
            BtnQuickExport.IsEnabled = true;
            BtnOpenWith.IsEnabled = !_selectedItem.IsDirectory;
            BtnCopyPath.IsEnabled = true;
            UpdateContextMenuState(selectedItems.Count, _selectedItem);
        }
        else if (selectedItems.Count > 1)
        {
            ShowMultiSelectionPane(selectedItems);
        }
        else
        {
            ClearSelection();
        }
    }

    private void ShowMultiSelectionPane(IReadOnlyList<Ext4Item> items)
    {
        _selectedItem = null;
        _cachedTextPreview = null;
        _cachedHexPreview = null;
        _cachedImagePreview = null;

        int fileCount = items.Count(i => i.IsRegularFile);
        int dirCount = items.Count(i => i.IsDirectory);
        ulong totalBytes = 0;
        foreach (var item in items)
        {
            if (item.IsRegularFile) totalBytes += item.Size;
        }

        TxtDetailName.Text = $"{items.Count} items selected";
        TxtDetailPath.Text = $"{fileCount} file(s), {dirCount} folder(s)";
        TxtDetailSize.Text = $"Selected file size: {DeviceManager.FormatBytes((long)totalBytes)}";
        TxtDetailPerms.Text = string.Empty;
        TxtDetailInode.Text = string.Empty;
        ResetHashDisplay();
        TxtPreview.Text = $"[{items.Count} items selected]\n\n• Drag and drop directly onto Windows Explorer or Desktop to copy.\n• Or click 'Export Selected...' to save to a Windows folder.";

        BtnExport.IsEnabled = true;
        BtnQuickExport.IsEnabled = true;
        BtnOpenWith.IsEnabled = false;
        BtnComputeHash.IsEnabled = false;
        BtnCopyPath.IsEnabled = false;

        RbViewText.IsChecked = true;
        RbViewMode_Checked(this, new RoutedEventArgs());
        UpdateContextMenuState(items.Count, null);
    }

    private void UpdateContextMenuState(int selectionCount, Ext4Item? singleItem)
    {
        bool hasSingle = selectionCount == 1 && singleItem != null;
        CtxOpenDefault.IsEnabled = hasSingle && !singleItem!.IsDirectory;
        CtxCopyToWindows.IsEnabled = selectionCount >= 1;
        CtxExport.IsEnabled = selectionCount >= 1;
        CtxCopyPath.IsEnabled = hasSingle;
        CtxCopyContent.IsEnabled = hasSingle && !singleItem!.IsDirectory;
        CtxProperties.IsEnabled = hasSingle;
    }

    private void LstFiles_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _deferredFileSelectionItem = null;
        _isFileDragCandidate = false;

        if (e.ClickCount != 1 || ActiveFileSystem == null) return;

        var originalSource = e.OriginalSource as DependencyObject;
        if (FindAncestor<ScrollBar>(originalSource) != null ||
            FindAncestor<GridViewColumnHeader>(originalSource) != null)
        {
            return;
        }

        var item = FindAncestor<ListViewItem>(originalSource);
        if (item == null) return;

        _fileDragStartPoint = e.GetPosition(LstFiles);
        _isFileDragCandidate = true;

        bool hasModifier = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
        if (item.IsSelected && LstFiles.SelectedItems.Count > 1 && !hasModifier)
        {
            _deferredFileSelectionItem = item;
            e.Handled = true;
        }
    }

    private void LstFiles_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_isFileDragCandidate || ActiveFileSystem == null)
        {
            return;
        }

        Point current = e.GetPosition(LstFiles);
        if (!HasExceededDragThreshold(_fileDragStartPoint, current))
        {
            return;
        }

        _isFileDragCandidate = false;
        _deferredFileSelectionItem = null;

        var selectedItems = LstFiles.SelectedItems
            .OfType<DisplayFileItem>()
            .Select(d => d.SourceItem)
            .ToList();

        if (selectedItems.Count > 0)
        {
            e.Handled = true;
            StartDragToWindows(selectedItems);
        }
    }

    private void LstFiles_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_deferredFileSelectionItem != null)
        {
            var item = _deferredFileSelectionItem;
            _deferredFileSelectionItem = null;
            LstFiles.SelectedItems.Clear();
            item.IsSelected = true;
            item.Focus();
        }
        _isFileDragCandidate = false;
    }

    private void LstFiles_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isFileDragCandidate = false;
        _deferredFileSelectionItem = null;
    }

    private void DirTreeView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isTreeDragCandidate = false;
        _treeDragItem = null;

        if (e.ClickCount != 1 || ActiveFileSystem == null) return;

        var originalSource = e.OriginalSource as DependencyObject;
        if (FindAncestor<ToggleButton>(originalSource) != null ||
            FindAncestor<ScrollBar>(originalSource) != null)
        {
            return;
        }

        var treeItem = FindAncestor<TreeViewItem>(originalSource);
        if (treeItem?.Tag is not string) return;

        _treeDragStartPoint = e.GetPosition(DirTreeView);
        _treeDragItem = treeItem;
        _isTreeDragCandidate = true;
    }

    private void DirTreeView_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed ||
            !_isTreeDragCandidate ||
            _treeDragItem?.Tag is not string path ||
            ActiveFileSystem == null)
        {
            return;
        }

        Point current = e.GetPosition(DirTreeView);
        if (!HasExceededDragThreshold(_treeDragStartPoint, current))
        {
            return;
        }

        _isTreeDragCandidate = false;
        _treeDragItem = null;

        try
        {
            var inode = ActiveFileSystem.ResolvePath(path);
            if (inode == null || !inode.IsDirectory) return;

            string folderName = path == "/"
                ? (string.IsNullOrWhiteSpace(ActiveFileSystem.Superblock.VolumeName)
                    ? "LinuxRoot"
                    : ActiveFileSystem.Superblock.VolumeName)
                : Path.GetFileName(path.TrimEnd('/'));

            var folderItem = new Ext4Item
            {
                Name = folderName,
                FullPath = path,
                InodeNumber = inode.InodeNumber,
                Inode = inode
            };

            e.Handled = true;
            StartDragToWindows(new[] { folderItem });
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Could not start folder drag: {ex.Message}";
        }
    }

    private void DirTreeView_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isTreeDragCandidate = false;
        _treeDragItem = null;
    }

    private void DirTreeView_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isTreeDragCandidate = false;
        _treeDragItem = null;
    }

    private void StartDragToWindows(IReadOnlyList<Ext4Item> items)
    {
        if (_activePartitionSession == null || items.Count == 0) return;

        var fs = _activePartitionSession.FileSystem;
        string rootFallback = string.IsNullOrWhiteSpace(fs.Superblock.VolumeName)
            ? "LinuxRoot"
            : fs.Superblock.VolumeName;

        Ext4TransferPlan plan;
        try
        {
            TxtStatus.Text = "Preparing drag-and-drop selection...";
            plan = Ext4TransferPlan.Build(fs, items, rootFallback);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Failed to prepare drag-and-drop: {ex.Message}";
            return;
        }

        if (plan.Entries.Count == 0)
        {
            TxtStatus.Text = plan.SkippedItems.Count > 0
                ? $"Cannot copy item: {plan.SkippedItems[0]}"
                : "Nothing to copy in selected item(s).";
            return;
        }

        string summary = DescribeTransferPlan(plan);
        TxtStatus.Text = $"Dragging {summary} to Windows Explorer...";

        DragDropOutcome outcome;
        _isInternalDragInProgress = true;
        try
        {
            outcome = VirtualFileDataObject.RunDragDrop(
                _activePartitionSession,
                plan.Entries,
                onAsyncStarted: () =>
                {
                    Interlocked.Increment(ref _activeAsyncTransfers);
                    Dispatcher.BeginInvoke(() =>
                    {
                        TxtStatus.Text = $"Copying {summary} to Windows...";
                    });
                },
                onAsyncCompleted: (hr, _) =>
                {
                    Interlocked.Decrement(ref _activeAsyncTransfers);
                    Dispatcher.BeginInvoke(() =>
                    {
                        TxtStatus.Text = hr >= 0
                            ? BuildTransferCompletedStatus(plan, summary)
                            : $"Drag-and-drop copy interrupted (0x{hr:X8}).";
                    });
                });
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Drag-and-drop failed: {ex.Message}";
            return;
        }
        finally
        {
            _isInternalDragInProgress = false;
        }

        if (outcome.StartedAsync)
        {
            return;
        }

        const int DRAGDROP_S_DROP = 0x00040100;
        if (outcome.HResult == DRAGDROP_S_DROP)
        {
            TxtStatus.Text = (outcome.FinalEffect != 0 || outcome.PerformedEffect != 0 || outcome.WasQueriedByTarget)
                ? BuildTransferCompletedStatus(plan, summary)
                : "Drag-and-drop finished.";
        }
        else if (DeviceManager.IsAdministrator() && !outcome.WasQueriedByTarget)
        {
            TxtStatus.Text = "Windows UAC blocks dragging from Administrator windows to standard Explorer. Press Ctrl+C (then Ctrl+V in Explorer) or use 'Export Selected...'.";
        }
        else
        {
            TxtStatus.Text = "Drag-and-drop cancelled.";
        }
    }

    private static string DescribeTransferPlan(Ext4TransferPlan plan)
    {
        if (plan.Entries.Count == 1)
        {
            var only = plan.Entries[0];
            return only.IsDirectory
                ? $"folder '{only.FileName}'"
                : $"'{only.FileName}' ({DeviceManager.FormatBytes((long)only.Size)})";
        }

        return $"{plan.FileCount} file(s) and {plan.DirectoryCount} folder(s) ({DeviceManager.FormatBytes((long)plan.TotalBytes)})";
    }

    private static string BuildTransferCompletedStatus(Ext4TransferPlan plan, string summary)
    {
        if (plan.SkippedItems.Count > 0)
        {
            return $"Copied {summary} to Windows ({plan.SkippedItems.Count} item(s) skipped).";
        }
        return $"Copied {summary} to Windows via drag-and-drop.";
    }

    private static bool HasExceededDragThreshold(Point start, Point current)
    {
        return Math.Abs(current.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
               Math.Abs(current.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;
    }

    private void LstFiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_selectedItem == null) return;

        if (_selectedItem.IsDirectory)
        {
            LoadDirectory(_selectedItem.FullPath);
        }
        else
        {
            OpenWithDefaultApp(_selectedItem);
        }
    }

    private static readonly HashSet<string> DangerousExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".msi", ".msp", ".mst", ".scr", ".pif", ".hta", ".lnk", ".reg",
        ".cpl", ".dll", ".sys", ".drv", ".ocx", ".jar", ".url", ".scf"
    };

    private void OpenWithDefaultApp(Ext4Item item)
    {
        if (ActiveFileSystem == null || item.IsDirectory) return;

        try
        {
            string safeName = Ext4TransferPlan.SanitizeWindowsName(Path.GetFileName(item.Name));
            string ext = Path.GetExtension(safeName);
            if (DangerousExecutableExtensions.Contains(ext))
            {
                string adminNote = DeviceManager.IsAdministrator()
                    ? "\n\nWARNING: Linux File Reader is running as Administrator — launching this file could run it with elevated privileges."
                    : string.Empty;

                var confirm = MessageBox.Show(
                    this,
                    $"'{safeName}' is an executable or script file ({ext}). Opening it will execute code from this disk image/drive on Windows.{adminNote}\n\nDo you still want to open it?",
                    "Security Warning — Executable File",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);

                if (confirm != MessageBoxResult.Yes)
                {
                    TxtStatus.Text = $"Canceled opening potentially unsafe file '{safeName}'.";
                    return;
                }
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "LinuxReader_Preview", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string tempFilePath = Path.Combine(tempDir, safeName);

            TxtStatus.Text = $"Extracting '{item.Name}' to open in Windows...";
            ActiveFileSystem.ExtractFile(item.Inode, tempFilePath);

            var psi = new ProcessStartInfo
            {
                FileName = tempFilePath,
                UseShellExecute = true
            };
            Process.Start(psi);
            TxtStatus.Text = $"Opened '{item.Name}' with default application.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not open file: {ex.Message}", "Open Error", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = $"Error opening file: {ex.Message}";
        }
    }

    private static string FormatHexDump(byte[] bytes, int maxBytes = 4096)
    {
        int length = Math.Min(bytes.Length, maxBytes);
        var sb = new StringBuilder();

        for (int lineOffset = 0; lineOffset < length; lineOffset += 16)
        {
            sb.Append($"{lineOffset:X8}  ");

            for (int i = 0; i < 16; i++)
            {
                if (i == 8) sb.Append(' ');
                if (lineOffset + i < length)
                {
                    sb.Append($"{bytes[lineOffset + i]:X2} ");
                }
                else
                {
                    sb.Append("   ");
                }
            }

            sb.Append(" |");

            for (int i = 0; i < 16 && (lineOffset + i) < length; i++)
            {
                byte b = bytes[lineOffset + i];
                sb.Append(b >= 32 && b <= 126 ? (char)b : '.');
            }

            sb.AppendLine("|");
        }

        if (bytes.Length > maxBytes)
        {
            sb.AppendLine($"\n... [Hex view truncated at {maxBytes / 1024} KB of {bytes.Length:N0} bytes] ...");
        }

        return sb.ToString();
    }

    private void UpdateDetailsPane(Ext4Item item)
    {
        TxtDetailName.Text = item.Name;
        TxtDetailPath.Text = $"Linux Path: {item.FullPath}";
        TxtDetailSize.Text = $"Size: {item.FormattedSize} ({item.Size:N0} bytes)";
        TxtDetailPerms.Text = $"Permissions: {item.Permissions}";
        TxtDetailInode.Text = $"Inode: {item.InodeNumber}";
        ResetHashDisplay();
        BtnComputeHash.IsEnabled = item.IsRegularFile && ActiveFileSystem != null;

        if (item.IsSymlink && !string.IsNullOrEmpty(item.SymlinkTarget))
        {
            TxtDetailPath.Text += $"\nPoints to: {item.SymlinkTarget}";
        }

        _cachedTextPreview = null;
        _cachedHexPreview = null;
        _cachedImagePreview = null;

        if (item.IsRegularFile && item.Size <= 10 * 1024 * 1024 && ActiveFileSystem != null)
        {
            try
            {
                // Read up to 256KB for previewing text / hex / image
                int maxRead = (int)Math.Min(item.Size, 256 * 1024);
                byte[] buffer = new byte[maxRead];
                using (var stream = ActiveFileSystem.OpenFile(item.Inode))
                {
                    int totalRead = 0;
                    while (totalRead < maxRead)
                    {
                        int r = stream.Read(buffer, totalRead, maxRead - totalRead);
                        if (r <= 0) break;
                        totalRead += r;
                    }
                    if (totalRead < maxRead)
                    {
                        Array.Resize(ref buffer, totalRead);
                    }
                }

                _cachedHexPreview = FormatHexDump(buffer);

                string ext = Path.GetExtension(item.Name).ToLowerInvariant();
                bool isImageExt = ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".ico";

                if (isImageExt)
                {
                    try
                    {
                        using var ms = new MemoryStream(buffer);
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                        bmp.Freeze();
                        _cachedImagePreview = bmp;
                    }
                    catch
                    {
                        _cachedImagePreview = null;
                    }
                }

                // Check text decode
                bool hasNullBytes = buffer.Any(b => b == 0);
                if (!hasNullBytes)
                {
                    _cachedTextPreview = Encoding.UTF8.GetString(buffer);
                }

                if (_cachedImagePreview != null)
                {
                    RbViewImage.IsChecked = true;
                }
                else if (!hasNullBytes && !string.IsNullOrEmpty(_cachedTextPreview))
                {
                    RbViewText.IsChecked = true;
                }
                else
                {
                    RbViewHex.IsChecked = true;
                }

                RbViewMode_Checked(this, new RoutedEventArgs());
            }
            catch (Exception ex)
            {
                TxtPreview.Text = $"[Preview unavailable: {ex.Message}]";
                RbViewText.IsChecked = true;
                RbViewMode_Checked(this, new RoutedEventArgs());
            }
        }
        else if (item.IsDirectory)
        {
            TxtPreview.Text = $"[Directory: {item.Name}]\nDouble-click to enter folder, or click 'Export' to copy entire folder tree to Windows.";
            RbViewText.IsChecked = true;
            RbViewMode_Checked(this, new RoutedEventArgs());
        }
        else
        {
            TxtPreview.Text = $"[File size exceeds 10MB ({item.FormattedSize})]\nUse 'Open in Windows App' or 'Export' to view this file.";
            RbViewText.IsChecked = true;
            RbViewMode_Checked(this, new RoutedEventArgs());
        }
    }

    private void RbViewMode_Checked(object sender, RoutedEventArgs e)
    {
        if (ScrollTextHex == null || ScrollImage == null) return;

        if (RbViewImage.IsChecked == true)
        {
            ScrollTextHex.Visibility = Visibility.Collapsed;
            ScrollImage.Visibility = Visibility.Visible;
            ImgPreview.Source = _cachedImagePreview;
        }
        else if (RbViewHex.IsChecked == true)
        {
            ScrollTextHex.Visibility = Visibility.Visible;
            ScrollImage.Visibility = Visibility.Collapsed;
            TxtPreview.Text = _cachedHexPreview ?? "// No hex data available";
        }
        else
        {
            ScrollTextHex.Visibility = Visibility.Visible;
            ScrollImage.Visibility = Visibility.Collapsed;
            TxtPreview.Text = _cachedTextPreview ?? "// No text preview available (Binary or Non-text format)";
        }
    }

    private void ClearSelection()
    {
        _selectedItem = null;
        _cachedTextPreview = null;
        _cachedHexPreview = null;
        _cachedImagePreview = null;

        TxtDetailName.Text = "No item selected";
        TxtDetailPath.Text = string.Empty;
        TxtDetailSize.Text = string.Empty;
        TxtDetailPerms.Text = string.Empty;
        TxtDetailInode.Text = string.Empty;
        ResetHashDisplay();
        TxtPreview.Text = "// File preview will appear here...";

        BtnExport.IsEnabled = false;
        BtnQuickExport.IsEnabled = false;
        BtnOpenWith.IsEnabled = false;
        BtnComputeHash.IsEnabled = false;
        BtnCopyPath.IsEnabled = false;

        RbViewText.IsChecked = true;
        RbViewMode_Checked(this, new RoutedEventArgs());
        UpdateContextMenuState(0, null);
    }

    private void BtnOpenWith_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            OpenWithDefaultApp(_selectedItem);
        }
    }

    private void ResetHashDisplay()
    {
        _hashCts?.Cancel();
        _hashCts?.Dispose();
        _hashCts = null;
        TxtDetailHashes.Text = string.Empty;
        TxtDetailHashes.Visibility = Visibility.Collapsed;
        BtnComputeHash.Content = "#️⃣ Compute SHA-256 / MD5";
    }

    private async void BtnComputeHash_Click(object sender, RoutedEventArgs e)
    {
        var item = _selectedItem;
        var fs = ActiveFileSystem;
        if (item == null || fs == null || item.IsDirectory)
            return;

        ResetHashDisplay();
        var cts = new CancellationTokenSource();
        _hashCts = cts;
        BtnComputeHash.IsEnabled = false;
        BtnComputeHash.Content = "Computing checksums...";
        TxtStatus.Text = $"Computing SHA-256 / MD5 for '{item.Name}'...";

        try
        {
            var result = await Task.Run(() => FileHashUtility.ComputeHashes(fs, item, cancellationToken: cts.Token), cts.Token);
            if (!cts.IsCancellationRequested && ReferenceEquals(_selectedItem, item))
            {
                TxtDetailHashes.Text = $"SHA-256: {result.Sha256}\nMD5:     {result.Md5}";
                TxtDetailHashes.Visibility = Visibility.Visible;
                TxtStatus.Text = $"Computed checksums for '{item.Name}' ({DeviceManager.FormatBytes((long)result.BytesProcessed)}).";
            }
        }
        catch (OperationCanceledException)
        {
            // Selection changed or canceled cleanly.
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                TxtStatus.Text = $"Hash error for '{item.Name}': {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_hashCts, cts))
            {
                BtnComputeHash.Content = "#️⃣ Compute SHA-256 / MD5";
                BtnComputeHash.IsEnabled = _selectedItem is { IsRegularFile: true } && ActiveFileSystem != null;
            }
        }
    }

    private void UpdatePinButtonUI()
    {
        bool pinned = _bookmarks.IsPinned(_currentDirectoryPath);
        BtnTogglePin.Content = pinned ? "★" : "☆";
        BtnTogglePin.Foreground = new SolidColorBrush(pinned ? Color.FromRgb(217, 119, 6) : Color.FromRgb(100, 116, 139));
        BtnTogglePin.ToolTip = pinned
            ? $"Unpin '{_currentDirectoryPath}'"
            : $"Pin '{_currentDirectoryPath}' to Bookmarks";
    }

    private void SaveBookmarksSafe()
    {
        try
        {
            UserBookmarksStore.Save(_bookmarks);
        }
        catch
        {
            // Non-fatal persistence failure.
        }
    }

    private void BtnTogglePin_Click(object sender, RoutedEventArgs e)
    {
        bool pinned = _bookmarks.TogglePinnedPath(_currentDirectoryPath);
        SaveBookmarksSafe();
        UpdatePinButtonUI();
        TxtStatus.Text = pinned
            ? $"Pinned '{_currentDirectoryPath}' to Bookmarks."
            : $"Removed '{_currentDirectoryPath}' from Bookmarks.";
    }

    private void BtnBookmarks_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        var pinnedHeader = new MenuItem { Header = "Pinned Linux Folders", IsEnabled = false, FontWeight = FontWeights.SemiBold };
        menu.Items.Add(pinnedHeader);
        if (_bookmarks.PinnedPaths.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(none pinned yet)", IsEnabled = false });
        }
        else
        {
            foreach (string pinnedPath in _bookmarks.PinnedPaths.ToList())
            {
                string targetPath = pinnedPath;
                var item = new MenuItem
                {
                    Header = $"📁 {targetPath}",
                    IsEnabled = ActiveFileSystem != null
                };
                item.Click += (_, _) => NavigateToEnteredPath(targetPath);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Recent Disk Images", IsEnabled = false, FontWeight = FontWeights.SemiBold });

        if (_bookmarks.RecentImages.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(no recent images)", IsEnabled = false });
        }
        else
        {
            foreach (string imgPath in _bookmarks.RecentImages.ToList())
            {
                string targetImg = imgPath;
                bool exists = File.Exists(targetImg);
                var item = new MenuItem
                {
                    Header = exists ? $"💿 {Path.GetFileName(targetImg)}" : $"⚠ {Path.GetFileName(targetImg)} (missing)",
                    ToolTip = targetImg,
                    IsEnabled = exists
                };
                item.Click += (_, _) => LoadDiskSource(targetImg, isImage: true);
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
            var clearRecent = new MenuItem { Header = "Clear Recent Images" };
            clearRecent.Click += (_, _) =>
            {
                _bookmarks.RecentImages.Clear();
                SaveBookmarksSafe();
                TxtStatus.Text = "Cleared recent disk images list.";
            };
            menu.Items.Add(clearRecent);
        }

        menu.PlacementTarget = BtnBookmarks;
        menu.IsOpen = true;
    }

    private async void CtxExportZip_Click(object sender, RoutedEventArgs e)
    {
        var fs = ActiveFileSystem;
        if (fs == null)
            return;

        var items = GetSelectedItemsForTransfer();
        if (items.Count == 0)
            return;

        string defaultName = items.Count == 1
            ? $"{Ext4TransferPlan.SanitizeWindowsName(items[0].Name)}.zip"
            : "linux-export.zip";

        var saveDialog = new SaveFileDialog
        {
            Title = "Export Selected Linux Items as ZIP Archive",
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = defaultName
        };

        if (saveDialog.ShowDialog() != true)
            return;

        string zipPath = saveDialog.FileName;
        var cts = new CancellationTokenSource();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _exportCts = cts;

        PbExport.Value = 0;
        PbExport.Visibility = Visibility.Visible;
        BtnCancelExport.Visibility = Visibility.Visible;
        TxtStatus.Text = $"Building ZIP archive '{Path.GetFileName(zipPath)}'...";

        try
        {
            var plan = await Task.Run(() => Ext4TransferPlan.Build(fs, items, fs.Superblock.VolumeName), cts.Token);
            var progress = new Progress<Ext4TransferProgress>(p =>
            {
                double pct = p.TotalBytes > 0
                    ? Math.Min(100.0, p.CopiedBytes * 100.0 / p.TotalBytes)
                    : (p.TotalEntries > 0 ? p.ProcessedEntries * 100.0 / p.TotalEntries : 0);
                PbExport.Value = pct;
                TxtStatus.Text = $"Zipping ({p.ProcessedEntries}/{p.TotalEntries}): {p.CurrentName}";
            });

            await Task.Run(() => fs.ExtractTransferPlanToZip(plan, zipPath, progress, cts.Token), cts.Token);
            PbExport.Value = 100;
            TxtStatus.Text = $"Exported {plan.FileCount} file(s) and {plan.DirectoryCount} folder(s) to '{zipPath}'.";
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = "ZIP export canceled. Partial archive removed.";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"ZIP export failed: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_exportCts, cts))
            {
                PbExport.Visibility = Visibility.Collapsed;
                BtnCancelExport.Visibility = Visibility.Collapsed;
                _exportCts.Dispose();
                _exportCts = null;
            }
        }
    }

    private void BtnCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            Clipboard.SetText(_selectedItem.FullPath);
            TxtStatus.Text = $"Copied path '{_selectedItem.FullPath}' to clipboard.";
        }
    }

    private void CtxOpenDefault_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            OpenWithDefaultApp(_selectedItem);
        }
    }

    private void CtxCopyPath_Click(object sender, RoutedEventArgs e)
    {
        BtnCopyPath_Click(sender, e);
    }

    private void CtxCopyContent_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem == null) return;

        if (!string.IsNullOrEmpty(_cachedTextPreview))
        {
            Clipboard.SetText(_cachedTextPreview);
            TxtStatus.Text = $"Copied text content of '{_selectedItem.Name}' to clipboard.";
        }
        else
        {
            MessageBox.Show("No text content available to copy for this item.", "Copy Notice", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void CtxProperties_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem == null) return;

        var sb = new StringBuilder();
        sb.AppendLine($"Name: {_selectedItem.Name}");
        sb.AppendLine($"Full Linux Path: {_selectedItem.FullPath}");
        sb.AppendLine($"Size: {_selectedItem.FormattedSize} ({_selectedItem.Size:N0} bytes)");
        sb.AppendLine($"Type: {_selectedItem.FileTypeName}");
        sb.AppendLine($"Permissions: {_selectedItem.Permissions} (Mode: 0x{_selectedItem.Inode.Mode:X4})");
        sb.AppendLine($"Inode Number: {_selectedItem.InodeNumber}");
        sb.AppendLine($"Links Count: {_selectedItem.Inode.LinksCount}");
        sb.AppendLine($"Flags: 0x{_selectedItem.Inode.Flags:X8} (Extents: {_selectedItem.Inode.UsesExtents})");
        sb.AppendLine($"Modified: {_selectedItem.ModifiedTime.LocalDateTime}");
        if (_selectedItem.IsSymlink && !string.IsNullOrEmpty(_selectedItem.SymlinkTarget))
        {
            sb.AppendLine($"Symlink Points To: {_selectedItem.SymlinkTarget}");
        }

        MessageBox.Show(sb.ToString(), $"Inode Metadata - {_selectedItem.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void CtxCopyToWindows_Click(object sender, RoutedEventArgs e)
    {
        await CopySelectionToWindowsClipboardAsync();
    }

    private List<Ext4Item> GetSelectedItemsForTransfer()
    {
        var selected = LstFiles.SelectedItems
            .OfType<DisplayFileItem>()
            .Select(d => d.SourceItem)
            .ToList();

        if (selected.Count > 0) return selected;

        if (_selectedItem != null)
        {
            selected.Add(_selectedItem);
            return selected;
        }

        if (IsFocusInside(DirTreeView) &&
            DirTreeView.SelectedItem is TreeViewItem treeItem &&
            treeItem.Tag is string path &&
            ActiveFileSystem != null)
        {
            var inode = ActiveFileSystem.ResolvePath(path);
            if (inode != null && inode.IsDirectory)
            {
                string folderName = path == "/"
                    ? (string.IsNullOrWhiteSpace(ActiveFileSystem.Superblock.VolumeName)
                        ? "LinuxRoot"
                        : ActiveFileSystem.Superblock.VolumeName)
                    : Path.GetFileName(path.TrimEnd('/'));
                selected.Add(new Ext4Item
                {
                    Name = folderName,
                    FullPath = path,
                    InodeNumber = inode.InodeNumber,
                    Inode = inode
                });
            }
        }

        return selected;
    }

    private static string ClipboardStagingRoot => Path.Combine(Path.GetTempPath(), "LinuxReader_Clipboard");

    private static void CleanupOldClipboardStaging()
    {
        try
        {
            if (!Directory.Exists(ClipboardStagingRoot)) return;
            DateTime cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (string dir in Directory.GetDirectories(ClipboardStagingRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch
                {
                    // Ignore directories locked by an active Explorer paste
                }
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private async Task CopySelectionToWindowsClipboardAsync()
    {
        if (_activePartitionSession == null) return;
        if (_exportCts != null)
        {
            TxtStatus.Text = "A transfer is already in progress. Cancel it before starting another.";
            return;
        }

        var selectedItems = GetSelectedItemsForTransfer();
        if (selectedItems.Count == 0) return;

        string stagingDir = Path.Combine(ClipboardStagingRoot, $"{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}");
        var plan = await RunPlanExtractionAsync(
            selectedItems,
            stagingDir,
            confirmLargeBytesThreshold: 2UL * 1024 * 1024 * 1024,
            actionVerb: "Staging for Windows Clipboard");

        if (plan == null)
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            return;
        }

        var topLevel = plan.GetTopLevelRelativePaths();
        if (topLevel.Count == 0) return;

        var dropList = new StringCollection();
        foreach (string rel in topLevel)
        {
            string fullPath = Path.Combine(stagingDir, rel);
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
            {
                dropList.Add(fullPath);
            }
        }

        if (dropList.Count == 0) return;

        Clipboard.SetFileDropList(dropList);
        TxtStatus.Text = $"Copied {DescribeTransferPlan(plan)} to Windows Clipboard — press Ctrl+V in Windows Explorer to paste.";
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_activePartitionSession == null) return;
        if (_exportCts != null)
        {
            MessageBox.Show(this, "An export is already in progress. Cancel it before starting another.", "Export Busy", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selectedItems = GetSelectedItemsForTransfer();

        if (selectedItems.Count == 0) return;

        if (selectedItems.Count == 1 && !selectedItems[0].IsDirectory)
        {
            var single = selectedItems[0];
            var singlePlan = Ext4TransferPlan.Build(_activePartitionSession.FileSystem, new[] { single }, maxRelativePathLength: int.MaxValue);
            if (singlePlan.Entries.Count == 0)
            {
                string reason = singlePlan.SkippedItems.Count > 0 ? singlePlan.SkippedItems[0] : "Unsupported item type";
                MessageBox.Show($"Cannot export '{single.Name}': {reason}", "Export Notice", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var targetEntry = singlePlan.Entries[0];
            if (targetEntry.IsDirectory)
            {
                await ExportItemsToFolderAsync(selectedItems, $"Select Windows destination folder for '{single.Name}'");
                return;
            }

            var saveDialog = new SaveFileDialog
            {
                Title = $"Save '{single.Name}' to Windows",
                FileName = targetEntry.FileName
            };

            if (saveDialog.ShowDialog() == true)
            {
                await ExportSingleFileAsync(targetEntry, saveDialog.FileName);
            }
            return;
        }

        string title = selectedItems.Count == 1
            ? $"Select Windows destination folder for '{selectedItems[0].Name}'"
            : $"Select Windows destination folder for {selectedItems.Count} selected items";
        await ExportItemsToFolderAsync(selectedItems, title);
    }

    private void BtnCancelExport_Click(object sender, RoutedEventArgs e)
    {
        _exportCts?.Cancel();
        BtnCancelExport.IsEnabled = false;
        TxtStatus.Text = "Cancelling export...";
    }

    private async Task ExportSingleFileAsync(Ext4TransferEntry entry, string destinationPath)
    {
        if (_activePartitionSession == null) return;

        var session = _activePartitionSession;
        var cts = new CancellationTokenSource();
        _exportCts = cts;

        PbExport.IsIndeterminate = entry.Size == 0;
        PbExport.Value = 0;
        PbExport.Visibility = Visibility.Visible;
        BtnCancelExport.IsEnabled = true;
        BtnCancelExport.Visibility = Visibility.Visible;
        TxtStatus.Text = $"Saving {entry.FileName}...";

        try
        {
            ulong totalBytes = Math.Max(1UL, entry.Size);
            ulong lastReported = 0;
            IProgress<long> progress = new Progress<long>(copied =>
            {
                if ((ulong)copied - lastReported >= 256 * 1024 || (ulong)copied >= entry.Size)
                {
                    lastReported = (ulong)copied;
                    PbExport.Value = Math.Min(100.0, copied * 100.0 / totalBytes);
                    TxtStatus.Text = $"Saving {entry.FileName}: {DeviceManager.FormatBytes(copied)} / {DeviceManager.FormatBytes((long)entry.Size)}";
                }
            });

            await Task.Run(() =>
            {
                using var lease = session.AcquireLease();
                session.FileSystem.ExtractFile(entry.SourceItem.Inode, destinationPath, progress, cts.Token);
            }, cts.Token);

            PbExport.Value = 100;
            MessageBox.Show($"File saved successfully:\n{destinationPath}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            TxtStatus.Text = $"Saved {entry.FileName}.";
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = $"Export of '{entry.FileName}' cancelled.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Export error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = $"Export error: {ex.Message}";
        }
        finally
        {
            PbExport.Visibility = Visibility.Collapsed;
            PbExport.IsIndeterminate = false;
            BtnCancelExport.Visibility = Visibility.Collapsed;
            _exportCts = null;
            cts.Dispose();
        }
    }

    private async Task ExportItemsToFolderAsync(IReadOnlyList<Ext4Item> items, string dialogTitle)
    {
        if (_activePartitionSession == null) return;

        var folderDialog = new OpenFolderDialog
        {
            Title = dialogTitle
        };

        if (folderDialog.ShowDialog() != true) return;

        var plan = await RunPlanExtractionAsync(
            items,
            folderDialog.FolderName,
            confirmLargeBytesThreshold: null,
            actionVerb: "Extracting");

        if (plan == null) return;

        string resultLocation = items.Count == 1
            ? Path.Combine(folderDialog.FolderName, plan.Entries[0].RelativePath)
            : folderDialog.FolderName;

        string skippedNote = plan.SkippedItems.Count > 0
            ? $"\n\nSkipped {plan.SkippedItems.Count} unsupported/special item(s)."
            : string.Empty;

        MessageBox.Show($"Successfully extracted {DescribeTransferPlan(plan)} to:\n{resultLocation}{skippedNote}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        TxtStatus.Text = plan.SkippedItems.Count > 0
            ? $"Extraction finished ({plan.SkippedItems.Count} item(s) skipped)."
            : "Extraction finished successfully.";
    }

    private async Task<Ext4TransferPlan?> RunPlanExtractionAsync(
        IReadOnlyList<Ext4Item> items,
        string destinationFolder,
        ulong? confirmLargeBytesThreshold,
        string actionVerb)
    {
        if (_activePartitionSession == null) return null;

        var session = _activePartitionSession;
        var cts = new CancellationTokenSource();
        _exportCts = cts;

        PbExport.IsIndeterminate = true;
        PbExport.Value = 0;
        PbExport.Visibility = Visibility.Visible;
        BtnCancelExport.IsEnabled = true;
        BtnCancelExport.Visibility = Visibility.Visible;
        TxtStatus.Text = "Scanning selection...";

        try
        {
            Ext4TransferPlan plan = await Task.Run(() =>
            {
                using var lease = session.AcquireLease();
                return Ext4TransferPlan.Build(session.FileSystem, items, maxRelativePathLength: int.MaxValue);
            }, cts.Token);

            if (plan.Entries.Count == 0)
            {
                MessageBox.Show("No extractable files or directories were found in the selection.", "Transfer Notice", MessageBoxButton.OK, MessageBoxImage.Information);
                TxtStatus.Text = "Nothing to transfer.";
                return null;
            }

            if (confirmLargeBytesThreshold.HasValue && plan.TotalBytes > confirmLargeBytesThreshold.Value)
            {
                var confirm = MessageBox.Show(
                    this,
                    $"Selected items total {DeviceManager.FormatBytes((long)plan.TotalBytes)}.\n\nCopying to the Windows Clipboard stages files in temporary storage on your system drive first. Continue?\n\n(Tip: Use 'Export Selected...' to copy directly to any drive without temporary staging.)",
                    "Large Clipboard Copy",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);

                if (confirm != MessageBoxResult.Yes)
                {
                    TxtStatus.Text = "Clipboard copy cancelled.";
                    return null;
                }
            }

            PbExport.IsIndeterminate = plan.TotalBytes == 0 && plan.Entries.Count == 0;
            var progress = new Progress<Ext4TransferProgress>(p =>
            {
                PbExport.IsIndeterminate = false;
                double pct = p.TotalBytes > 0
                    ? p.CopiedBytes * 100.0 / p.TotalBytes
                    : p.ProcessedEntries * 100.0 / Math.Max(1, p.TotalEntries);
                PbExport.Value = Math.Min(100.0, pct);
                TxtStatus.Text = $"{actionVerb} ({p.ProcessedEntries}/{p.TotalEntries}): {p.CurrentName}";
            });

            await Task.Run(() =>
            {
                using var lease = session.AcquireLease();
                session.FileSystem.ExtractTransferPlan(plan, destinationFolder, progress, cts.Token);
            }, cts.Token);

            PbExport.Value = 100;
            return plan;
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = $"{actionVerb} cancelled.";
            return null;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Transfer error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = $"{actionVerb} failed: {ex.Message}";
            return null;
        }
        finally
        {
            PbExport.Visibility = Visibility.Collapsed;
            PbExport.IsIndeterminate = false;
            BtnCancelExport.Visibility = Visibility.Collapsed;
            _exportCts = null;
            cts.Dispose();
        }
    }

    private void CleanUpResources()
    {
        CancelPendingSearch();
        _activePartitionSession?.Release();
        _activePartitionSession = null;
        _activeDiskLease?.Release();
        _activeDiskLease = null;
        _currentFolderItems.Clear();
        _currentDirectoryPath = "/";
        ClearSelection();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (Volatile.Read(ref _activeAsyncTransfers) > 0 || _exportCts != null)
        {
            var result = MessageBox.Show(
                this,
                "A file transfer or export to Windows is still in progress.\n\nClosing Linux Reader now will interrupt it. Close anyway?",
                "Transfer In Progress",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            _exportCts?.Cancel();
        }

        WindowStateManager.SaveState(this, ColLeftPane.ActualWidth, ColRightPane.ActualWidth);
    }

    protected override void OnClosed(EventArgs e)
    {
        CleanUpResources();
        base.OnClosed(e);
    }
}
