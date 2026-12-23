using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;
using WinUIEx;

namespace AppGroup {
    public class GroupItem : INotifyPropertyChanged {
        public required string GroupId { get; init; }
        public required JsonObject Snapshot { get; init; }
        public int Slot { get; init; }
        private string groupName = "";
        public string GroupName {
            get => groupName;
            set { if (groupName != value) { groupName = value; OnPropertyChanged(nameof(GroupName)); } }
        }
        private string groupIcon = "";
        public string GroupIcon {
            get => groupIcon;
            set { if (groupIcon != value) { groupIcon = value; OnPropertyChanged(nameof(GroupIcon)); } }
        }
        private List<string> pathIcons = new();
        public List<string> PathIcons {
            get => pathIcons;
            set { if (pathIcons != value) { pathIcons = value; OnPropertyChanged(nameof(PathIcons)); } }
        }
        public string AdditionalIconsText => AdditionalIconsCount > 0 ? $"+{AdditionalIconsCount}" : string.Empty;
        private int additionalIconsCount;
        public int AdditionalIconsCount {
            get => additionalIconsCount;
            set {
                if (additionalIconsCount != value) {
                    additionalIconsCount = value;
                    OnPropertyChanged(nameof(AdditionalIconsCount));
                    OnPropertyChanged(nameof(AdditionalIconsText));
                }
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public sealed partial class MainWindow : WinUIEx.WindowEx {
        private readonly Dictionary<int, EditGroupWindow> _openEditWindows = new Dictionary<int, EditGroupWindow>();
        private BackupHelper _backupHelper;
        private ObservableCollection<GroupItem> GroupItems;
        private FileSystemWatcher _fileWatcher;
        private readonly object _loadLock = new object();
        private string tempIcon;
        private readonly IconHelper _iconHelper;
        private DispatcherTimer debounceTimer;

        
        private DispatcherTimer _watcherDebounceTimer;

        private SupportDialogHelper _supportDialogHelper;
        private bool _isReordering = false;
        private IntPtr _hwnd;
        private NativeMethods.SubclassProc _subclassProc;
        private const int SUBCLASS_ID = 2;
        private bool _wasHidden = false;
        private CancellationTokenSource _dragCleanupCts;

        private readonly CancellationTokenSource _windowCloseCts = new CancellationTokenSource();
        private bool _isIconDragging = false;
        public MainWindow() {
            InitializeComponent();
            _hwnd = WindowNative.GetWindowHandle(this);
            SubclassWindow();
            _backupHelper = new BackupHelper(this);

            GroupItems = new ObservableCollection<GroupItem>();
            GroupListView.ItemsSource = GroupItems;
            _iconHelper = new IconHelper();

            this.CenterOnScreen();
            this.MinHeight = 600;
            this.MinWidth = 530;
            this.ExtendsContentIntoTitleBar = true;

            var iconPath = Path.Combine(AppContext.BaseDirectory, "AppGroup.ico");
            this.AppWindow.SetIcon(iconPath);


            _ = LoadGroupsAsync();
            SetupFileWatcher();
            ThemeHelper.UpdateTitleBarColors(this);

            debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            debounceTimer.Tick += FilterGroups;

            _watcherDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _watcherDebounceTimer.Tick += async (s, e) => {
                _watcherDebounceTimer.Stop();
                await LoadGroupsAsync();
            };

            _supportDialogHelper = new SupportDialogHelper(this);
            NativeMethods.SetCurrentProcessExplicitAppUserModelID("AppGroup.Main");
            this.Activated += Window_Activated;
            this.AppWindow.Closing += AppWindow_Closing;
            SetWindowIcon();
            _ = CheckForUpdatesOnStartupAsync();
        }

        private void PlayContentScaleUp() {
            var content = this.Content as FrameworkElement;
            if (content == null) return;

            content.Opacity = 0;
            content.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            content.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = 0.95, ScaleY = 0.95 };

            var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            var fadeAnim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(100)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
                }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fadeAnim, content);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fadeAnim, "Opacity");

            var scaleXAnim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation {
                From = 0.95,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
                }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(scaleXAnim, content.RenderTransform);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(scaleXAnim, "ScaleX");

            var scaleYAnim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation {
                From = 0.95,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
                }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(scaleYAnim, content.RenderTransform);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(scaleYAnim, "ScaleY");

            sb.Children.Add(fadeAnim);
            sb.Children.Add(scaleXAnim);
            sb.Children.Add(scaleYAnim);
            sb.Begin();
        }

        private void Window_Activated(object sender, WindowActivatedEventArgs e) {
            if (e.WindowActivationState == WindowActivationState.CodeActivated) {
                if (_wasHidden) {
                    PlayContentScaleUp();
                    _wasHidden = false;
                }
            }
        }

        private void SubclassWindow() {
            _subclassProc = new NativeMethods.SubclassProc(SubclassProc);
            NativeMethods.SetWindowSubclass(_hwnd, _subclassProc, SUBCLASS_ID, IntPtr.Zero);
        }

        private IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData) {
            if (msg == NativeMethods.WM_COPYDATA) {
                try {
                    NativeMethods.COPYDATASTRUCT cds = (NativeMethods.COPYDATASTRUCT)Marshal.PtrToStructure(
                        lParam, typeof(NativeMethods.COPYDATASTRUCT));
                    if (cds.dwData == (IntPtr)100) {
                        string command = Marshal.PtrToStringUni(cds.lpData);
                        if (command == "__SHOW_MAIN__") {
                            DispatcherQueue.TryEnqueue(() => {
                                NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_RESTORE);
                                NativeMethods.SetForegroundWindow(_hwnd);
                                this.AppWindow.IsShownInSwitchers = true;
                            });
                            return (IntPtr)1;
                        }
                    }
                }
                catch (Exception ex) {
                    Debug.WriteLine($"MainWindow SubclassProc error: {ex.Message}");
                }
            }
            return NativeMethods.DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        private async Task CheckForUpdatesOnStartupAsync() {
            try {
                await Task.Delay(2000);
                var settings = await SettingsHelper.LoadSettingsAsync();
                if (!settings.CheckForUpdatesOnStartup) return;

                var updateInfo = await UpdateChecker.CheckForUpdatesAsync();
                if (updateInfo.UpdateAvailable && this.Content?.XamlRoot != null)
                    await ShowUpdateDialogAsync(updateInfo);
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error checking for updates on startup: {ex.Message}");
            }
        }

        private async Task ShowUpdateDialogAsync(UpdateChecker.UpdateInfo updateInfo) {
            try {
                if (this.Content?.XamlRoot == null) return;
                var dialog = new ContentDialog {
                    Title = "Update Available",
                    Content = $"A new version of AppGroup is available!\n\n" +
                              $"Current version: {updateInfo.CurrentVersion}\n" +
                              $"Latest version: {updateInfo.LatestVersion}\n\n" +
                              "Would you like to download the update?",
                    PrimaryButtonText = "Download",
                    CloseButtonText = "Later",
                    XamlRoot = this.Content.XamlRoot
                };
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                    UpdateChecker.OpenReleasesPage(updateInfo.ReleaseUrl);
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error showing update dialog: {ex.Message}");
            }
        }

        private void SetWindowIcon() {
            try {
                IntPtr hWnd = WindowNative.GetWindowHandle(this);
                var iconPath = Path.Combine(AppContext.BaseDirectory, "AppGroup.ico");
                if (File.Exists(iconPath)) {
                    IntPtr hIcon = NativeMethods.LoadIcon(iconPath);
                    if (hIcon != IntPtr.Zero) {
                        NativeMethods.SendMessage(hWnd, NativeMethods.WM_SETICON, NativeMethods.ICON_SMALL, hIcon);
                        NativeMethods.SendMessage(hWnd, NativeMethods.WM_SETICON, NativeMethods.ICON_BIG, hIcon);
                    }
                }
            }
            catch (Exception ex) {
                Debug.WriteLine($"Failed to set window icon: {ex.Message}");
            }
        }

        private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args) {
            args.Cancel = true;
            try {
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(this.Content.XamlRoot);
                foreach (var popup in popups) {
                    if (popup.Child is ContentDialog dialog) dialog.Hide();
                }
            }
            catch { }

            _windowCloseCts.Cancel();

            NativeMethods.GetCursorPos(out NativeMethods.POINT cursorPos);
            int screenWidth = NativeMethods.GetSystemMetrics(0);
            NativeMethods.SetCursorPos(screenWidth - 1, cursorPos.Y);
       
            this.Hide();
            _wasHidden = true;
            await Task.Delay(10);

            NativeMethods.SetCursorPos(cursorPos.X, cursorPos.Y);
            this.AppWindow.IsShownInSwitchers = false;
        }

        private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e) {
            debounceTimer.Stop();
            debounceTimer.Start();
        }

        private void FilterGroups(object sender, object e) {
            debounceTimer.Stop();
            string searchQuery = SearchTextBox.Text.ToLower();
            var filteredGroups = GroupItems.Where(g => g.GroupName.ToLower().Contains(searchQuery)).ToList();
            GroupListView.ItemsSource = searchQuery.Length > 0 ? new ObservableCollection<GroupItem>(filteredGroups) : GroupItems;
            GroupsCount.Text = GroupListView.Items.Count > 1
                ? GroupListView.Items.Count + " Groups"
                : GroupListView.Items.Count == 1 ? "1 Group" : "";
        }

        private string[] _dragOrder = Array.Empty<string>();

        private void GroupListView_DragItemsStarting(object sender, DragItemsStartingEventArgs e) {
            if (_isIconDragging) {
                _isIconDragging = false;
                e.Cancel = true; 
                return;
            }

            _dragOrder = GroupListView.Items.OfType<GroupItem>().Select(g => g.GroupId).ToArray();
            _isReordering = true;
            if (e.Items.Count > 0 && e.Items[0] is GroupItem draggedItem) {
                if (string.IsNullOrWhiteSpace(draggedItem.GroupName)) return;
                e.Data.Properties.Add("DraggedGroupId", draggedItem.GroupId);
            }
        }
      
        private async void GroupListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) {
            try {
                if (args.DropResult == DataPackageOperation.Move) {
                    string[] after = GroupListView.Items.OfType<GroupItem>().Select(g => g.GroupId).ToArray();
                    JsonConfigHelper.Store.ReorderGroups(_dragOrder, after);
                }
            }
            catch (Exception ex) { await ReportError(ex); }
            finally {
                _isReordering = false;
                await LoadGroupsAsync();
            }
        }

        private async Task ReportError(Exception ex) {
            await new ContentDialog {
                Title = "Group operation failed", Content = ex.Message,
                CloseButtonText = "OK", XamlRoot = Content.XamlRoot
            }.ShowAsync();
        }

        private void SetupFileWatcher() {
            string jsonFilePath = JsonConfigHelper.GetDefaultConfigPath();
            string directoryPath = Path.GetDirectoryName(jsonFilePath);
            string fileName = Path.GetFileName(jsonFilePath);

            _fileWatcher = new FileSystemWatcher(directoryPath, fileName) {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
            };

            void ScheduleReload(object sender, FileSystemEventArgs args) {
                if (_isReordering) return;
                DispatcherQueue.TryEnqueue(() => {
                    _watcherDebounceTimer.Stop();
                    _watcherDebounceTimer.Start();
                });
            }
            _fileWatcher.Changed += ScheduleReload;
            _fileWatcher.Created += ScheduleReload;
            _fileWatcher.Renamed += ScheduleReload;
            _fileWatcher.EnableRaisingEvents = true;
        }

        private void Reload(object sender, RoutedEventArgs e) => _ = LoadGroupsAsync();

        private readonly SemaphoreSlim _loadingSemaphore = new SemaphoreSlim(1, 1);

        private async Task<List<GroupItem>> ProcessGroupsInParallelAsync(
            JsonObject groupDictionary, CancellationToken cancellationToken) {
            var options = new ParallelOptions {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
                CancellationToken = cancellationToken
            };
            var newGroupItems = new ConcurrentBag<GroupItem>();

            await Parallel.ForEachAsync(groupDictionary, options, async (property, token) => {
                if (!int.TryParse(property.Key, out int groupId)) return;
                try {
                    var groupItem = await CreateGroupItemAsync(groupId, property.Value!.AsObject());
                    newGroupItems.Add(groupItem);
                }
                catch (Exception ex) {
                    Debug.WriteLine($"Error processing group {groupId}: {ex.Message}");
                }
            });

            return newGroupItems.OrderBy(g => g.Slot).ToList();
        }

        private async Task<List<GroupItem>> ProcessGroupsSequentiallyAsync(
            JsonObject groupDictionary, CancellationToken cancellationToken) {
            var newGroupItems = new List<GroupItem>();
            foreach (var property in groupDictionary) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!int.TryParse(property.Key, out int groupId)) continue;
                try {
                    var groupItem = await CreateGroupItemAsync(groupId, property.Value!.AsObject());
                    newGroupItems.Add(groupItem);
                }
                catch (Exception ex) {
                    Debug.WriteLine($"Error processing group {groupId}: {ex.Message}");
                }
            }
            return newGroupItems.OrderBy(g => g.Slot).ToList();
        }

        private void HandleLoadingError(Exception ex) {
            Debug.WriteLine($"Critical error loading groups: {ex.Message}");
        }

        public async Task LoadGroupsAsync() {
            await _loadingSemaphore.WaitAsync();
            try {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCloseCts.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                var groupDictionary = await Task.Run(JsonConfigHelper.ReadCurrentRoot, cts.Token);

                var processingTask = groupDictionary.Count >= 5
                    ? ProcessGroupsInParallelAsync(groupDictionary, cts.Token)
                    : ProcessGroupsSequentiallyAsync(groupDictionary, cts.Token);

                var updatedGroupItems = await processingTask.ConfigureAwait(false);

                DispatcherQueue.TryEnqueue(() => {
                    GroupItems.Clear();
                    foreach (var group in updatedGroupItems) GroupItems.Add(group);
                    FilterGroups(this, EventArgs.Empty);
                    EmptyView.Visibility = GroupListView.Items.Count == 0
                        ? Visibility.Visible : Visibility.Collapsed;

                    GroupTrayManager.SyncFromJson();
                });
            }
            catch (OperationCanceledException) {
                Debug.WriteLine("Group loading cancelled or timed out.");
            }
            catch (Exception ex) {
                HandleLoadingError(ex);
            }
            finally {
                _loadingSemaphore.Release();
            }
        }
        private async Task<GroupItem> CreateGroupItemAsync(int groupId, JsonObject groupNode) {
            var groupItem = new GroupItem {
                GroupId = GroupStore.Id(groupNode),
                Slot = groupId,
                Snapshot = groupNode,
                GroupName = groupNode["groupName"]!.GetValue<string>(),
                GroupIcon = IconHelper.FindOrigIcon(groupNode["groupIcon"]?.GetValue<string>() ?? "")
            };

            var items = AppGroupConfigSchema.GetItems(groupNode);
            if (items.Count > 0) {
                string outputDirectory = Path.Combine(AppPaths.BaseDataPath, "Icons");
                Directory.CreateDirectory(outputDirectory);
                IEnumerable<JsonObject> pathEntries = items.OfType<JsonObject>();
                if (groupNode["sortMode"]?.GetValue<string>() == "Alphabetical") {
                    pathEntries = pathEntries.OrderBy(item => {
                        string? name = item["displayName"]?.GetValue<string>();
                        return string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(item["target"]!.GetValue<string>()) : name;
                    }, StringComparer.OrdinalIgnoreCase);
                }
                var iconPaths = new List<string>();
                //foreach (var path in paths.Where(p => p.Value != null)) {
                foreach (var path in pathEntries) {
                    if (_windowCloseCts.IsCancellationRequested) break;

                    string filePath = path["target"]!.GetValue<string>();
                    string? iconResult;
                    string? effectiveCustomIcon = path["icon"]?.GetValue<string>();
                    if (effectiveCustomIcon != null && File.Exists(effectiveCustomIcon)) {
                        iconResult = effectiveCustomIcon;
                    }
                    else {
                        string? cachedIconPath;
                        try {
                            cachedIconPath = Path.GetExtension(filePath).Equals(".url", StringComparison.OrdinalIgnoreCase)
                                ? await IconHelper.GetUrlFileIconAsync(filePath)
                                : await IconCache.GetIconPathAsync(filePath);
                        }
                        catch (Exception ex) {
                            Debug.WriteLine($"Icon load failed for {filePath}: {ex.Message}");
                            cachedIconPath = null;
                        }

                        if (string.IsNullOrEmpty(cachedIconPath) || !File.Exists(cachedIconPath))
                            cachedIconPath = await ReGenerateIconAsync(filePath, outputDirectory);

                        iconResult = cachedIconPath;
                    }

                    if (!string.IsNullOrEmpty(iconResult)) iconPaths.Add(iconResult);
                }

                var validIconPaths = iconPaths.Where(File.Exists).ToList();
                int maxIconsToShow = 7;
                groupItem.PathIcons.AddRange(validIconPaths.Take(maxIconsToShow));
                groupItem.AdditionalIconsCount = Math.Max(0, validIconPaths.Count - maxIconsToShow);
            }

            return groupItem;
        }
       
        private async Task<string> ReGenerateIconAsync(string filePath, string outputDirectory) {
            try {
                if (IconCache.TryGetCachedPath(filePath, out _)) {
                    // Entry exists and PNG is on disk — no eviction needed
                }
                else {
                    // No valid entry — InvalidateEntry is a no-op here but safe to call
                    IconCache.InvalidateEntry(filePath);
                }

                string regeneratedIconPath = await IconCache.GetIconPathAsync(filePath);
                if (!string.IsNullOrEmpty(regeneratedIconPath) && File.Exists(regeneratedIconPath))
                    return regeneratedIconPath;
            }
            catch (Exception ex) {
                Debug.WriteLine($"Icon regeneration failed for {filePath}: {ex.Message}");
            }
            return null;
        }

        private async void ExportBackupButton_Click(object sender, RoutedEventArgs e) =>
            await _backupHelper.ExportBackupAsync();

        private async void ImportBackupButton_Click(object sender, RoutedEventArgs e) =>
            await _backupHelper.ImportBackupAsync();

        private void ForceTaskbarUpdate_Click(object sender, RoutedEventArgs e) =>
            TaskbarManager.ForceTaskbarUpdateAsync();

        private void AddGroup(object sender, RoutedEventArgs e) {
            EditGroupHelper.Activate();
        }

        private async void GitHubButton_Click(object sender, RoutedEventArgs e) =>
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/iandiv"));

        private async void CoffeeButton_Click(object sender, RoutedEventArgs e) =>
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://ko-fi.com/iandiv/tip"));

        private void EditButton_Click(object sender, RoutedEventArgs e) {
            if (sender is Button button && button.DataContext is GroupItem selectedGroup) {
                EditGroupHelper.Activate(selectedGroup.GroupId);
            }
        }

        private async void DeleteButton_Click(object sender, RoutedEventArgs e) {
            if (sender is MenuFlyoutItem menuItem && menuItem.DataContext is GroupItem selectedGroup) {
                ContentDialog deleteDialog = new ContentDialog {
                    Title = "Delete",
                    Content = $"Are you sure you want to delete the group \"{selectedGroup.GroupName}\"?",
                    PrimaryButtonText = "Delete",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.Content.XamlRoot
                };
                var result = await deleteDialog.ShowAsync();
                if (result == ContentDialogResult.Primary) {
                    try { JsonConfigHelper.Store.Delete(selectedGroup.GroupId, selectedGroup.Snapshot); }
                    catch (Exception ex) { await ReportError(ex); }
                    await LoadGroupsAsync();
                }
            }
        }

        private async void SettingsButton_Click(object sender, RoutedEventArgs e) {
            try {
                SettingsDialog settingsDialog = new SettingsDialog {
                    XamlRoot = this.Content.XamlRoot
                };
                await settingsDialog.ShowAsync();
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error showing settings dialog: {ex.Message}");
                ContentDialog errorDialog = new ContentDialog {
                    Title = "Error",
                    Content = "Failed to open settings dialog.",
                    CloseButtonText = "OK",
                    XamlRoot = this.Content.XamlRoot
                };
                await errorDialog.ShowAsync();
            }
        }
        private async void GroupIcon_DragStarting(UIElement sender, DragStartingEventArgs e) {
            if (((FrameworkElement)sender).DataContext is not GroupItem draggedItem) return;
            if (string.IsNullOrWhiteSpace(draggedItem.GroupName)) return;

            _isIconDragging = true;
            var deferral = e.GetDeferral();
            try {
                string path = JsonConfigHelper.EnsureShortcut(draggedItem.GroupId);
                var storageFile = await StorageFile.GetFileFromPathAsync(path);
                e.Data.SetStorageItems(new List<IStorageItem> { storageFile });
                e.AllowedOperations = DataPackageOperation.Link;
                e.Data.RequestedOperation = DataPackageOperation.Link;

            }
            catch (Exception ex) {
                _isIconDragging = false;
                Debug.WriteLine($"GroupIcon drag error: {ex.Message}");
            }
            finally {
                deferral.Complete();
            }
        }

        private async void ImportTbgButton_Click(object sender, RoutedEventArgs e) {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            StorageFolder rootFolder = await picker.PickSingleFolderAsync();
            if (rootFolder == null) return;
            try {

                string configPath = await TbgImporter.ResolveConfigFolderAsync(rootFolder);
                var previews = await TbgImporter.ScanGroupsAsync(configPath);
                if (previews.Count == 0) {
                    var emptyDialog = new ContentDialog {
                        Title = "Import from TaskbarGroups",
                        Content = "No valid TaskbarGroups groups found in that folder.",
                        CloseButtonText = "OK",
                        XamlRoot = this.Content.XamlRoot
                    };
                    await emptyDialog.ShowAsync();
                    return;
                }
                var importDialog = new TbgImportDialog(previews) {
                    XamlRoot = this.Content.XamlRoot
                };
                await importDialog.ShowAsync();
                if (!importDialog.ImportConfirmed) return;
                var selected = importDialog.GetSelected();
                if (selected.Count == 0) return;
                // Duplicate protection
                var import = await TbgImporter.ImportSelectedAsync(selected);


                await LoadGroupsAsync();
                var doneDialog = new ContentDialog {
                    Title = "Import Complete",
                    Content = $"Added {import.Added.Count} groups, including {import.Copies} conflict copies. Skipped {import.Skipped} identical groups.",
                    CloseButtonText = "OK",
                    XamlRoot = this.Content.XamlRoot
                };
                await doneDialog.ShowAsync();
            }
            catch (Exception ex) {
                var dialog = new ContentDialog {
                    Title = "Import Failed",
                    Content = $"Error: {ex.Message}",
                    CloseButtonText = "OK",
                    XamlRoot = this.Content.XamlRoot
                };
                await dialog.ShowAsync();
            }
        }

        //private void GroupIcon_DropCompleted(UIElement sender, DropCompletedEventArgs e) {
        //    // nothing to clean up
        //}
        private void GroupIcon_DropCompleted(UIElement sender, DropCompletedEventArgs e) {
            _isIconDragging = false;
        }

        private async void DuplicateButton_Click(object sender, RoutedEventArgs e) {
            if (sender is MenuFlyoutItem menuItem && menuItem.DataContext is GroupItem selectedGroup) {
                try {
                    string id = JsonConfigHelper.Store.Duplicate(selectedGroup.GroupId);
                    JsonConfigHelper.EnsureShortcut(id);
                }
                catch (Exception ex) { await ReportError(ex); }
                await LoadGroupsAsync();
            }
        }

        private async void OpenLocationButton_Click(object sender, RoutedEventArgs e) {
            if (sender is MenuFlyoutItem menuItem && menuItem.DataContext is GroupItem selectedGroup)
                try {
                    string link = JsonConfigHelper.EnsureShortcut(selectedGroup.GroupId);
                    Process.Start("explorer.exe", $"/select,\"{link}\"");
                }
                catch (Exception ex) { await ReportError(ex); }
        }

        private void GroupListView_SelectionChanged(object sender, SelectionChangedEventArgs e) {
            if (GroupListView.SelectedItem is GroupItem selectedGroup) {
                EditGroupHelper.Activate(selectedGroup.GroupId);
            }
        }
    }
}