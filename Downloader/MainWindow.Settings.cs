using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using UniversalDownloader.Services;

namespace UniversalDownloader
{
    public partial class MainWindow
    {
        private const string SettingsKeyLastDownloadPath = "LastDownloadPath";
        private const string SettingsKeyAutoDetectClipboard = "AutoDetectClipboard";
        private const string SettingsKeyEmbedMetadata = "EmbedMetadata";
        private const string SettingsKeyDownloadSubtitles = "DownloadSubtitles";
        private const string SettingsKeyMinimizeToTray = "MinimizeToTray";
        private const string SettingsKeyMultiConnectionAcceleration = "MultiConnectionAcceleration";
        private const string SettingsKeyMaxConnections = "MaxConnections";
        private const string SettingsKeyBandwidthLimit = "BandwidthLimit";
        private const string SettingsKeyEnableSponsorBlock = "EnableSponsorBlock";
        private const string SettingsKeySponsorBlockRemove = "SponsorBlockRemove";
        private const string SettingsKeyDownloadLyrics = "DownloadLyrics";
        private const string SettingsKeyFilenameTemplate = "FilenameTemplate";
        private const string SettingsKeyLiveStreamHotkey = "LiveStreamHotkey";
        private const string SettingsKeyAutoCheckUpdates = "AutoCheckUpdates";

        public bool AutoDetectClipboardEnabled { get; set; } = true;
        public bool EmbedMetadataEnabled { get; set; } = true;
        public bool DownloadSubtitlesEnabled { get; set; } = false;
        public bool MultiConnectionAccelerationEnabled { get; set; } = true;
        public int MaxConnections { get; set; } = 8;
        public long BandwidthLimitBytesPerSecond { get; set; } = 0; // 0 = Unlimited
        public bool EnableSponsorBlock { get; set; } = false;
        public bool SponsorBlockRemove { get; set; } = true;
        public bool DownloadLyricsEnabled { get; set; } = false;
        public bool AutoCheckUpdatesEnabled { get; set; } = true;
        public string FilenameTemplate { get; set; } = "{title}";
        public string LiveStreamHotkey { get; set; } = "F9";

        private string GetSettingsFilePath()
        {
            string appFolder = DependencyManager.GetSettingsDirectory();
            return Path.Combine(appFolder, "settings.json");
        }

        private void LoadSettings()
        {
            string settingsFile = GetSettingsFilePath();
            if (File.Exists(settingsFile))
            {
                try
                {
                    JObject settings = JObject.Parse(File.ReadAllText(settingsFile));
                    
                    // Last download path
                    if (settings.TryGetValue(SettingsKeyLastDownloadPath, out JToken? pathToken))
                    {
                        string? savedPath = pathToken?.ToString();
                        if (savedPath != null && Directory.Exists(savedPath))
                        {
                            SelectedDirectory = savedPath;
                            if (SettingsDirectoryPathTextBox != null)
                            {
                                SettingsDirectoryPathTextBox.Text = savedPath;
                            }
                        }
                        else
                        {
                            SelectedDirectory = null;
                        }
                    }

                    if (settings.TryGetValue(SettingsKeyAutoDetectClipboard, out JToken? clipToken) && clipToken != null)
                    {
                        AutoDetectClipboardEnabled = clipToken.ToObject<bool>();
                        if (_clipboardMonitor != null) _clipboardMonitor.IsEnabled = AutoDetectClipboardEnabled;
                    }

                    if (settings.TryGetValue(SettingsKeyEmbedMetadata, out JToken? metaToken) && metaToken != null)
                    {
                        EmbedMetadataEnabled = metaToken.ToObject<bool>();
                    }

                    if (settings.TryGetValue(SettingsKeyDownloadSubtitles, out JToken? subToken) && subToken != null)
                    {
                        DownloadSubtitlesEnabled = subToken.ToObject<bool>();
                    }

                    if (settings.TryGetValue(SettingsKeyMinimizeToTray, out JToken? trayToken) && trayToken != null)
                    {
                        MinimizeToTrayEnabled = trayToken.ToObject<bool>();
                    }

                    if (settings.TryGetValue(SettingsKeyMultiConnectionAcceleration, out JToken? accelToken) && accelToken != null)
                    {
                        MultiConnectionAccelerationEnabled = accelToken.ToObject<bool>();
                        if (_downloadService != null) _downloadService.EnableMultiConnectionAcceleration = MultiConnectionAccelerationEnabled;
                    }

                    if (settings.TryGetValue(SettingsKeyMaxConnections, out JToken? maxConnToken) && maxConnToken != null)
                    {
                        MaxConnections = maxConnToken.ToObject<int>();
                        if (MaxConnections < 1) MaxConnections = 1;
                        if (MaxConnections > 32) MaxConnections = 32;
                    }

                    if (settings.TryGetValue(SettingsKeyBandwidthLimit, out JToken? bwToken) && bwToken != null)
                    {
                        BandwidthLimitBytesPerSecond = bwToken.ToObject<long>();
                        BandwidthLimiter.Instance.MaxBytesPerSecond = BandwidthLimitBytesPerSecond;
                    }

                    if (settings.TryGetValue(SettingsKeyEnableSponsorBlock, out JToken? sbToken) && sbToken != null)
                    {
                        EnableSponsorBlock = sbToken.ToObject<bool>();
                    }

                    if (settings.TryGetValue(SettingsKeySponsorBlockRemove, out JToken? sbrToken) && sbrToken != null)
                    {
                        SponsorBlockRemove = sbrToken.ToObject<bool>();
                    }

                    if (settings.TryGetValue(SettingsKeyDownloadLyrics, out JToken? lyricsToken) && lyricsToken != null)
                    {
                        DownloadLyricsEnabled = lyricsToken.ToObject<bool>();
                    }

                    if (settings.TryGetValue(SettingsKeyFilenameTemplate, out JToken? tmplToken) && tmplToken != null)
                    {
                        string? t = tmplToken.ToString();
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            FilenameTemplate = t;
                        }
                    }

                    if (settings.TryGetValue(SettingsKeyLiveStreamHotkey, out JToken? hotkeyToken) && hotkeyToken != null)
                    {
                        string? hk = hotkeyToken.ToString();
                        if (!string.IsNullOrWhiteSpace(hk))
                        {
                            LiveStreamHotkey = hk;
                        }
                    }

                    if (settings.TryGetValue(SettingsKeyAutoCheckUpdates, out JToken? updateToken) && updateToken != null)
                    {
                        AutoCheckUpdatesEnabled = updateToken.ToObject<bool>();
                    }

                    if (_downloadService != null)
                    {
                        _downloadService.CustomFilenameTemplate = FilenameTemplate;
                        _downloadService.MaxConcurrentConnections = MaxConnections;
                        _downloadService.EnableSponsorBlock = EnableSponsorBlock;
                        _downloadService.SponsorBlockRemove = SponsorBlockRemove;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error loading settings: {ex.Message}");
                    SelectedDirectory = null;
                }
            }

            if (SettingsAppVersionText != null)
            {
                SettingsAppVersionText.Text = $" (v{UpdateService.GetCurrentAppVersion()})";
            }
        }

        private async Task SaveSettingAsync(string key, string value)
        {
            try
            {
                string settingsFile = GetSettingsFilePath();
                JObject settings;
                if (File.Exists(settingsFile))
                {
                    try
                    {
                        string jsonContent = await Task.Run(() => File.ReadAllText(settingsFile));
                        settings = JObject.Parse(jsonContent);
                    }
                    catch { settings = new JObject(); }
                }
                else { settings = new JObject(); }
                settings[key] = value;
                string outputJson = settings.ToString(Newtonsoft.Json.Formatting.Indented);
                await Task.Run(() => File.WriteAllText(settingsFile, outputJson));
                Debug.WriteLine($"Setting '{key}' saved asynchronously.");
            }
            catch (Exception ex) { Debug.WriteLine($"Failed to write setting '{key}' asynchronously: {ex.Message}"); }
        }

        private void SaveSetting(string key, string value)
        {
            string settingsFile = GetSettingsFilePath();
            JObject settings;
            if (File.Exists(settingsFile))
            {
                try { settings = JObject.Parse(File.ReadAllText(settingsFile)); } catch { settings = new JObject(); }
            }
            else { settings = new JObject(); }
            settings[key] = value;
            try { File.WriteAllText(settingsFile, settings.ToString(Newtonsoft.Json.Formatting.Indented)); }
            catch (Exception ex) { Debug.WriteLine($"Failed to write setting '{key}': {ex.Message}"); }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (MainScrollViewer != null) MainScrollViewer.Visibility = Visibility.Collapsed;
            if (HistoryScrollViewer != null) HistoryScrollViewer.Visibility = Visibility.Collapsed;
            if (ConverterScrollViewer != null) ConverterScrollViewer.Visibility = Visibility.Collapsed;
            if (QueueScrollViewer != null) QueueScrollViewer.Visibility = Visibility.Collapsed;
            if (SearchScrollViewer != null) SearchScrollViewer.Visibility = Visibility.Collapsed;
            if (LiveStreamScrollViewer != null) LiveStreamScrollViewer.Visibility = Visibility.Collapsed;
            if (CompressorScrollViewer != null) CompressorScrollViewer.Visibility = Visibility.Collapsed;
            if (GifWebpScrollViewer != null) GifWebpScrollViewer.Visibility = Visibility.Collapsed;
            if (SettingsScrollViewer != null) SettingsScrollViewer.Visibility = Visibility.Visible;
            if (SettingsDirectoryPathTextBox != null && !string.IsNullOrEmpty(SelectedDirectory))
            {
                SettingsDirectoryPathTextBox.Text = SelectedDirectory;
            }

            if (AutoDetectClipboardCheckBox != null) AutoDetectClipboardCheckBox.IsChecked = AutoDetectClipboardEnabled;
            if (EmbedMetadataCheckBox != null) EmbedMetadataCheckBox.IsChecked = EmbedMetadataEnabled;
            if (DownloadSubtitlesCheckBox != null) DownloadSubtitlesCheckBox.IsChecked = DownloadSubtitlesEnabled;
            if (MinimizeToTrayCheckBox != null) MinimizeToTrayCheckBox.IsChecked = MinimizeToTrayEnabled;
            if (MultiConnectionAccelerationCheckBox != null) MultiConnectionAccelerationCheckBox.IsChecked = MultiConnectionAccelerationEnabled;
            if (SponsorBlockCheckBox != null) SponsorBlockCheckBox.IsChecked = EnableSponsorBlock;
            if (DownloadLyricsCheckBox != null) DownloadLyricsCheckBox.IsChecked = DownloadLyricsEnabled;
            if (AutoCheckUpdatesCheckBox != null) AutoCheckUpdatesCheckBox.IsChecked = AutoCheckUpdatesEnabled;
            if (FilenameTemplateTextBox != null) FilenameTemplateTextBox.Text = FilenameTemplate;

            if (LiveStreamHotkeyComboBox != null)
            {
                foreach (ComboBoxItem item in LiveStreamHotkeyComboBox.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), LiveStreamHotkey, StringComparison.OrdinalIgnoreCase))
                    {
                        LiveStreamHotkeyComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            UpdateCookiesStatusUI();
        }

        private void UpdateCookiesStatusUI()
        {
            if (SettingsCookiesStatusText != null)
            {
                string? cPath = DownloadService.FindAvailableCookiesFile();
                if (!string.IsNullOrWhiteSpace(cPath) && File.Exists(cPath))
                {
                    var fi = new FileInfo(cPath);
                    SettingsCookiesStatusText.Text = $"Active ({fi.Length / 1024 + 1} KB) - {Path.GetFileName(cPath)}";
                }
                else
                {
                    SettingsCookiesStatusText.Text = "No cookies.txt found (needed for age-restricted videos)";
                }
            }
        }

        private void LiveStreamHotkeyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LiveStreamHotkeyComboBox?.SelectedItem is ComboBoxItem item && item.Tag is string key)
            {
                LiveStreamHotkey = key;
                SaveSetting(SettingsKeyLiveStreamHotkey, LiveStreamHotkey);
                UpdateLiveStreamHotkeyDisplay();
            }
        }

        private void BackToDownloader_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsScrollViewer != null) SettingsScrollViewer.Visibility = Visibility.Collapsed;
            if (HistoryScrollViewer != null) HistoryScrollViewer.Visibility = Visibility.Collapsed;
            if (ConverterScrollViewer != null) ConverterScrollViewer.Visibility = Visibility.Collapsed;
            if (CompressorScrollViewer != null) CompressorScrollViewer.Visibility = Visibility.Collapsed;
            if (GifWebpScrollViewer != null) GifWebpScrollViewer.Visibility = Visibility.Collapsed;
            if (QueueScrollViewer != null) QueueScrollViewer.Visibility = Visibility.Collapsed;
            if (MainScrollViewer != null) MainScrollViewer.Visibility = Visibility.Visible;
        }

        private void SettingCheckbox_Changed(object sender, RoutedEventArgs e)
        {
            if (AutoDetectClipboardCheckBox != null)
            {
                AutoDetectClipboardEnabled = AutoDetectClipboardCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyAutoDetectClipboard, AutoDetectClipboardEnabled.ToString().ToLower());
                if (_clipboardMonitor != null) _clipboardMonitor.IsEnabled = AutoDetectClipboardEnabled;
            }

            if (EmbedMetadataCheckBox != null)
            {
                EmbedMetadataEnabled = EmbedMetadataCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyEmbedMetadata, EmbedMetadataEnabled.ToString().ToLower());
            }

            if (DownloadSubtitlesCheckBox != null)
            {
                DownloadSubtitlesEnabled = DownloadSubtitlesCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyDownloadSubtitles, DownloadSubtitlesEnabled.ToString().ToLower());
            }

            if (MinimizeToTrayCheckBox != null)
            {
                MinimizeToTrayEnabled = MinimizeToTrayCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyMinimizeToTray, MinimizeToTrayEnabled.ToString().ToLower());
            }

            if (MultiConnectionAccelerationCheckBox != null)
            {
                MultiConnectionAccelerationEnabled = MultiConnectionAccelerationCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyMultiConnectionAcceleration, MultiConnectionAccelerationEnabled.ToString().ToLower());
                if (_downloadService != null) _downloadService.EnableMultiConnectionAcceleration = MultiConnectionAccelerationEnabled;
            }

            if (SponsorBlockCheckBox != null)
            {
                EnableSponsorBlock = SponsorBlockCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyEnableSponsorBlock, EnableSponsorBlock.ToString().ToLower());
                if (_downloadService != null) _downloadService.EnableSponsorBlock = EnableSponsorBlock;
            }

            if (DownloadLyricsCheckBox != null)
            {
                DownloadLyricsEnabled = DownloadLyricsCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyDownloadLyrics, DownloadLyricsEnabled.ToString().ToLower());
            }

            if (AutoCheckUpdatesCheckBox != null)
            {
                AutoCheckUpdatesEnabled = AutoCheckUpdatesCheckBox.IsChecked == true;
                SaveSetting(SettingsKeyAutoCheckUpdates, AutoCheckUpdatesEnabled.ToString().ToLower());
            }
        }

        private void FilenameTemplateTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (FilenameTemplateTextBox != null)
            {
                string tmpl = FilenameTemplateTextBox.Text?.Trim() ?? "{title}";
                if (string.IsNullOrWhiteSpace(tmpl)) tmpl = "{title}";
                FilenameTemplate = tmpl;
                if (_downloadService != null) _downloadService.CustomFilenameTemplate = FilenameTemplate;
                SaveSetting(SettingsKeyFilenameTemplate, FilenameTemplate);
            }
        }

        private void TemplateChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && FilenameTemplateTextBox != null)
            {
                string token = btn.Tag.ToString() ?? "";
                if (!string.IsNullOrEmpty(token))
                {
                    int caret = FilenameTemplateTextBox.CaretIndex;
                    string current = FilenameTemplateTextBox.Text ?? "";
                    FilenameTemplateTextBox.Text = current.Insert(caret, token);
                    FilenameTemplateTextBox.CaretIndex = caret + token.Length;
                    FilenameTemplateTextBox.Focus();
                }
            }
        }

        private void ResetTemplate_Click(object sender, RoutedEventArgs e)
        {
            FilenameTemplate = "{title}";
            if (FilenameTemplateTextBox != null)
            {
                FilenameTemplateTextBox.Text = "{title}";
            }
            if (_downloadService != null) _downloadService.CustomFilenameTemplate = "{title}";
            SaveSetting(SettingsKeyFilenameTemplate, "{title}");
        }

        private async void UpdateYtDlp_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsYtDlpStatus != null)
            {
                SettingsYtDlpStatus.Text = "Checking for updates...";
            }
            try
            {
                await _dependencyManager.InitializeDependenciesAsync();
                if (SettingsYtDlpStatus != null)
                {
                    SettingsYtDlpStatus.Text = "Ready (Updated)";
                }
            }
            catch (Exception ex)
            {
                if (SettingsYtDlpStatus != null)
                {
                    SettingsYtDlpStatus.Text = $"Update failed: {ex.Message}";
                }
            }
        }

        private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsUpdateStatusText != null)
            {
                SettingsUpdateStatusText.Text = "Checking GitHub Releases...";
            }

            await CheckForAppUpdatesAsync(silent: false);

            if (SettingsUpdateStatusText != null)
            {
                if (_latestUpdateInfo != null && _latestUpdateInfo.IsUpdateAvailable)
                {
                    SettingsUpdateStatusText.Text = $"Update available: v{_latestUpdateInfo.LatestVersion} ✨";
                }
                else
                {
                    SettingsUpdateStatusText.Text = $"You're on the latest version (v{UpdateService.GetCurrentAppVersion()}).";
                }
            }
        }

        private void OpenToolsFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = DependencyManager.GetSettingsDirectory();
                if (Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{dir}\"",
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to open tools folder: {ex.Message}");
            }
        }

        private void ImportCookies_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select exported cookies.txt file",
                Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
                DefaultExt = ".txt"
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    string target = Path.Combine(DependencyManager.GetSettingsDirectory(), "cookies.txt");
                    File.Copy(dialog.FileName, target, true);
                    UpdateCookiesStatusUI();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to import cookies: {ex.Message}");
                }
            }
        }
    }
}
