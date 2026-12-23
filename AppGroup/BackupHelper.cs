using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using WinUIEx;

namespace AppGroup {
    public class BackupHelper {
        private readonly Window _parentWindow;

        public BackupHelper(Window parentWindow) {
            _parentWindow = parentWindow;
        }

        public async Task ExportBackupAsync() {
            var savePicker = new FileSavePicker {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"AppGroup_Backup_{DateTime.Now:yyyyMMdd_HHmmss}"
            };
            savePicker.FileTypeChoices.Add("Backup File", new List<string> { ".agz" });

            // Initialize COM for WinRT file picker
            InitializeWithWindow.Initialize(savePicker, _parentWindow.GetWindowHandle());

            StorageFile backupFile = await savePicker.PickSaveFileAsync();
            if (backupFile == null) return;

            // Show progress dialog
            var progressDialog = new ContentDialog {
                Title = "Exporting Backup",
                Content = new ProgressBar {
                    IsIndeterminate = true
                },
                XamlRoot = _parentWindow.Content.XamlRoot
            };

            try {
                // Show progress dialog
                var progressTask = progressDialog.ShowAsync();

                // Paths
                await Task.Run(() => GroupArchive.Export(JsonConfigHelper.Store, backupFile.Path, AppPaths.BaseDataPath));
                progressDialog.Hide();

                // Show success message
                await ShowMessageDialogAsync("Backup Successful", "Your AppGroup configuration has been exported.");
            }
            catch (Exception ex) {
                // Close progress dialog
                progressDialog.Hide();

                // Show error message
                await ShowMessageDialogAsync("Export Failed", $"An error occurred: {ex.Message}");
                Debug.WriteLine($"Backup export error: {ex}");
            }
        }
        public async Task ImportBackupAsync() {
            var filePicker = new FileOpenPicker {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            filePicker.FileTypeFilter.Add(".agz");

            // Initialize COM for WinRT file picker
            InitializeWithWindow.Initialize(filePicker, _parentWindow.GetWindowHandle());

            StorageFile backupFile = await filePicker.PickSingleFileAsync();
            if (backupFile == null) return;

            // Show progress dialog
            try {
                using var archive = new GroupArchive(backupFile.Path);
                var previews = AppGroupConfigSchema.EnumerateGroups(archive.Root).Select(pair => {
                    var group = pair.Value;
                    var items = AppGroupConfigSchema.GetItems(group);
                    string id = GroupStore.Id(group);
                    return new BackupGroupPreviewItem {
                        GroupId = id,
                        GroupName = group["groupName"]!.GetValue<string>(),
                        ShortcutCount = items.Count,
                        Details = $"{items.Count} items · {id}"
                    };
                }).ToList();
                var dialog = new BackupImportDialog(previews) { XamlRoot = _parentWindow.Content.XamlRoot };
                await dialog.ShowAsync();
                var selected = dialog.GetSelectedIds();
                if (!dialog.ImportConfirmed || selected.Count == 0) return;
                var result = await Task.Run(() => archive.Import(JsonConfigHelper.Store, selected, AppPaths.BaseDataPath));
                foreach (string id in result.Added) JsonConfigHelper.EnsureShortcut(id);
                if (_parentWindow is MainWindow main) await main.LoadGroupsAsync();
                await ShowMessageDialogAsync("Import complete",
                    $"Added {result.Added.Count} groups, including {result.Copies} conflict copies. " +
                    $"Skipped {result.Skipped} identical groups. Unresolved subgroup links: {result.Unresolved}.");
            }
            catch (Exception ex) {
                await ShowMessageDialogAsync("Import failed", ex.Message);
            }
        }

        private async Task ShowMessageDialogAsync(string title, string content) {
            var messageDialog = new ContentDialog {
                Title = title,
                Content = content,
                CloseButtonText = "OK",
                XamlRoot = _parentWindow.Content.XamlRoot
            };

            await messageDialog.ShowAsync();
        }
    }
}
