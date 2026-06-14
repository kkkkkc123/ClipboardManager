using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Forms = System.Windows.Forms;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using RadioButton = System.Windows.Controls.RadioButton;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextBox = System.Windows.Controls.TextBox;
using WinRtBitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;
using WpfBitmapFrame = System.Windows.Media.Imaging.BitmapFrame;

namespace ClipboardManager;

public partial class MainWindow : Window
{
    private static readonly string LocalAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string AppDataDirectory =
        Path.Combine(LocalAppData, "ClipboardManager");
    private static readonly string LegacyAppDataDirectory =
        Path.Combine(LocalAppData, "GlassClipboard");

    private const int WmClipboardUpdate = 0x031D;
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0xA117;
    private const uint ModAlt = 0x0001;
    private const uint VkV = 0x56;
    private const byte VkControl = 0x11;
    private const byte KeyeventfKeyup = 0x0002;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtTransientWindow = 3;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupRegistryValueName = "ClipboardManager";

    private HwndSource? _source;
    private string _activeFilter = "All";
    private bool _settingClipboard;
    private bool _allowClose;
    private bool _loadingSettings;
    private IntPtr _previousForegroundWindow;
    private readonly ClipboardStore _store;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly DispatcherTimer _cleanupTimer;
    private readonly string _favoritesPath = Path.Combine(AppDataDirectory, "favorites.json");
    private readonly string _imagesDirectory = Path.Combine(AppDataDirectory, "Images");
    private readonly string _databasePath = Path.Combine(AppDataDirectory, "clipboard.db");

    public ObservableCollection<ClipboardEntry> Items { get; } = [];
    public ICollectionView ItemsView { get; }

    public MainWindow()
    {
        InitializeComponent();
        MigrateLegacyAppData();
        _store = new ClipboardStore(_databasePath);
        ItemsView = CollectionViewSource.GetDefaultView(Items);
        ItemsView.Filter = FilterItem;
        DataContext = this;
        Items.CollectionChanged += (_, _) => UpdateEmptyState();
        LoadStoredEntries();
        MigrateLegacyFavorites();
        LoadRetentionSetting();
        LoadStartupSetting();
        PurgeExpiredEntries(showStatus: false);
        _cleanupTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromHours(6)
        };
        _cleanupTimer.Tick += (_, _) => PurgeExpiredEntries(showStatus: false);
        _cleanupTimer.Start();
        _notifyIcon = CreateNotifyIcon();
    }

    private static void MigrateLegacyAppData()
    {
        if (!Directory.Exists(LegacyAppDataDirectory))
        {
            return;
        }

        Directory.CreateDirectory(AppDataDirectory);
        foreach (var fileName in new[] { "clipboard.db", "clipboard.db-shm", "clipboard.db-wal", "favorites.json" })
        {
            var source = Path.Combine(LegacyAppDataDirectory, fileName);
            var destination = Path.Combine(AppDataDirectory, fileName);
            if (File.Exists(source) && !File.Exists(destination))
            {
                File.Copy(source, destination);
            }
        }

        var legacyImages = Path.Combine(LegacyAppDataDirectory, "Images");
        var newImages = Path.Combine(AppDataDirectory, "Images");
        if (!Directory.Exists(legacyImages))
        {
            return;
        }

        Directory.CreateDirectory(newImages);
        foreach (var source in Directory.EnumerateFiles(legacyImages, "*.png"))
        {
            var destination = Path.Combine(newImages, Path.GetFileName(source));
            if (!File.Exists(destination))
            {
                File.Copy(source, destination);
            }
        }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WndProc);
        AddClipboardFormatListener(handle);
        if (!RegisterHotKey(handle, HotkeyId, ModAlt, VkV))
        {
            StatusText.Text = "Alt+V 已被其他程序占用";
        }

        var cornerPreference = DwmwcpRound;
        DwmSetWindowAttribute(
            handle,
            DwmwaWindowCornerPreference,
            ref cornerPreference,
            Marshal.SizeOf<int>());

        var borderColor = DwmColorNone;
        DwmSetWindowAttribute(
            handle,
            DwmwaBorderColor,
            ref borderColor,
            Marshal.SizeOf<int>());

        var backdropType = DwmsbtTransientWindow;
        DwmSetWindowAttribute(
            handle,
            DwmwaSystemBackdropType,
            ref backdropType,
            Marshal.SizeOf<int>());

        TryCaptureClipboard();
        UpdateEmptyState();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        UnregisterHotKey(handle, HotkeyId);
        RemoveClipboardFormatListener(handle);
        _source?.RemoveHook(WndProc);
        _cleanupTimer.Stop();
        _notifyIcon.Dispose();
    }

    private IntPtr WndProc(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message == WmClipboardUpdate && !_settingClipboard)
        {
            Dispatcher.BeginInvoke(TryCaptureClipboard);
        }
        else if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            ShowFromHotkey();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void TryCaptureClipboard()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                CaptureClipboardImage();
            }
            else if (Clipboard.ContainsText())
            {
                CaptureClipboardText();
            }
            else
            {
                return;
            }

            TrimHistory();
            ItemsView.Refresh();
        }
        catch (COMException)
        {
            StatusText.Text = "剪贴板正忙，等待下一次更新";
        }
    }

    private void CaptureClipboardText()
    {
        var text = Clipboard.GetText().Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var existing = Items.FirstOrDefault(item =>
            item.Kind == ClipboardEntryKind.Text && item.Content == text);
        MoveEntryToHistoryFront(existing ?? new ClipboardEntry(text));
        StatusText.Text = "已捕获新的文本";
    }

    private void CaptureClipboardImage()
    {
        var image = Clipboard.GetImage();
        if (image is null)
        {
            return;
        }

        Directory.CreateDirectory(_imagesDirectory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(WpfBitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var bytes = stream.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var imagePath = Path.Combine(_imagesDirectory, $"{hash}.png");
        if (!File.Exists(imagePath))
        {
            File.WriteAllBytes(imagePath, bytes);
        }

        var existing = Items.FirstOrDefault(item =>
            item.Kind == ClipboardEntryKind.Image
            && string.Equals(item.ImagePath, imagePath, StringComparison.OrdinalIgnoreCase));
        MoveEntryToHistoryFront(existing ?? ClipboardEntry.CreateImage(imagePath));
        StatusText.Text = "已保存新的剪贴板图片";
    }

    private void MoveEntryToHistoryFront(ClipboardEntry entry)
    {
        if (Items.Contains(entry))
        {
            Items.Remove(entry);
        }

        entry.MarkCaptured();
        Items.Insert(0, entry);
        _store.SaveEntry(entry);
    }

    private void TrimHistory()
    {
        while (Items.Count(item => item.IsInHistory) > 100)
        {
            var oldestHistory = Items.Last(item => item.IsInHistory);
            if (oldestHistory.IsFavorite)
            {
                oldestHistory.IsInHistory = false;
                _store.SaveEntry(oldestHistory);
            }
            else
            {
                RemoveEntry(oldestHistory);
            }
        }
    }

    private bool FilterItem(object item)
    {
        if (item is not ClipboardEntry entry)
        {
            return false;
        }

        if (_activeFilter == "Favorite" && !entry.IsFavorite)
        {
            return false;
        }

        if (_activeFilter == "All" && !entry.IsInHistory)
        {
            return false;
        }

        var query = SearchBox?.Text.Trim();
        return string.IsNullOrEmpty(query)
            || entry.SearchText.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private async Task CopyEntryAsync(ClipboardEntry? entry, bool autoPaste)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            _settingClipboard = true;
            if (entry.Kind == ClipboardEntryKind.Image && entry.ImageSource is BitmapSource image)
            {
                Clipboard.SetImage(image);
                StatusText.Text = "图片已复制到剪贴板";
            }
            else
            {
                Clipboard.SetText(entry.Content);
                StatusText.Text = "文本已复制到剪贴板";
            }
        }
        finally
        {
            _settingClipboard = false;
        }

        if (autoPaste && _previousForegroundWindow != IntPtr.Zero)
        {
            Hide();
            await Task.Delay(120);
            SetForegroundWindow(_previousForegroundWindow);
            await Task.Delay(80);
            keybd_event(VkControl, 0, 0, UIntPtr.Zero);
            keybd_event((byte)VkV, 0, 0, UIntPtr.Zero);
            keybd_event((byte)VkV, 0, KeyeventfKeyup, UIntPtr.Zero);
            keybd_event(VkControl, 0, KeyeventfKeyup, UIntPtr.Zero);
            _previousForegroundWindow = IntPtr.Zero;
        }
    }

    private void FilterButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string filter })
        {
            _activeFilter = filter;
            ItemsView?.Refresh();
            UpdateEmptyState();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ItemsView.Refresh();
        UpdateEmptyState();
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ClipboardEntry entry })
        {
            entry.IsFavorite = !entry.IsFavorite;
            if (!entry.IsFavorite && !entry.IsInHistory)
            {
                RemoveEntry(entry);
            }

            SaveFavorites();
            ItemsView.Refresh();
            UpdateEmptyState();
        }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ClipboardEntry entry })
        {
            DeleteEntryFromCurrentView(entry);
            ItemsView.Refresh();
            UpdateEmptyState();
        }
    }

    private void SaveImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ClipboardEntry { Kind: ClipboardEntryKind.Image } entry }
            || string.IsNullOrEmpty(entry.ImagePath)
            || !File.Exists(entry.ImagePath))
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存剪贴板图片",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = ".png",
            AddExtension = true,
            FileName = $"剪贴板图片-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };

        if (dialog.ShowDialog(this) == true)
        {
            File.Copy(entry.ImagePath, dialog.FileName, overwrite: true);
            StatusText.Text = "图片已保存";
        }
    }

    private async void OcrButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ClipboardEntry { Kind: ClipboardEntryKind.Image } entry }
            || string.IsNullOrEmpty(entry.ImagePath)
            || !File.Exists(entry.ImagePath))
        {
            return;
        }

        if (entry.HasOcrText)
        {
            StatusText.Text = "可在图片下方拖选并复制识别文字";
            return;
        }

        if (sender is Button button)
        {
            button.IsEnabled = false;
            StatusText.Text = "正在识别图片文字...";
            try
            {
                var storageFile = await StorageFile.GetFileFromPathAsync(entry.ImagePath);
                using var stream = await storageFile.OpenReadAsync();
                var decoder = await WinRtBitmapDecoder.CreateAsync(stream);
                using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied);
                var engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine is null)
                {
                    StatusText.Text = "系统未安装可用的 OCR 语言";
                    return;
                }

                var result = await engine.RecognizeAsync(softwareBitmap);
                var text = string.Join(
                    Environment.NewLine,
                    result.Lines
                        .Select(line => line.Text.TrimEnd())
                        .Where(line => !string.IsNullOrWhiteSpace(line)));
                entry.OcrText = string.IsNullOrWhiteSpace(text) ? null : text;
                _store.SaveEntry(entry);
                ItemsView.Refresh();
                StatusText.Text = entry.HasOcrText
                    ? "文字识别完成，再次点击可复制"
                    : "图片中未识别到文字";
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or COMException)
            {
                StatusText.Text = "图片文字识别失败";
            }
            finally
            {
                button.IsEnabled = true;
            }
        }
    }

    private void RetentionDaysBox_PreviewTextInput(
        object sender,
        TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(character => !char.IsDigit(character));
    }

    private void RetentionDaysBox_Pasting(
        object sender,
        DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            e.CancelCommand();
            return;
        }

        var text = e.DataObject.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrWhiteSpace(text)
            || text.Any(character => !char.IsDigit(character))
            || !int.TryParse(text, out var days)
            || days is < 1 or > 10)
        {
            e.CancelCommand();
        }
    }

    private void RetentionDaysBox_PreviewKeyDown(
        object sender,
        System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitRetentionDays();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void RetentionDaysBox_LostKeyboardFocus(
        object sender,
        KeyboardFocusChangedEventArgs e) =>
        CommitRetentionDays();

    private void CommitRetentionDays()
    {
        if (_loadingSettings)
        {
            return;
        }

        if (!int.TryParse(RetentionDaysBox.Text, out var days)
            || days is < 1 or > 10)
        {
            RetentionDaysBox.Text = _store.GetRetentionDays().ToString();
            StatusText.Text = "自动清理天数只能是 1–10 的整数";
            return;
        }

        _store.SetRetentionDays(days);
        RetentionDaysBox.Text = days.ToString();
        PurgeExpiredEntries(showStatus: true);
    }

    private void LoadStartupSetting()
    {
        _loadingSettings = true;
        try
        {
            using var startupKey = Registry.CurrentUser.OpenSubKey(StartupRegistryPath);
            StartupToggle.IsChecked =
                startupKey?.GetValue(StartupRegistryValueName) is string command
                && IsCurrentExecutableCommand(command);
        }
        catch (Exception)
        {
            StartupToggle.IsChecked = false;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void StartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
        {
            return;
        }

        var enableStartup = StartupToggle.IsChecked == true;
        try
        {
            using var startupKey = Registry.CurrentUser.CreateSubKey(StartupRegistryPath, writable: true)
                ?? throw new InvalidOperationException("无法打开开机启动设置。");

            if (enableStartup)
            {
                startupKey.SetValue(
                    StartupRegistryValueName,
                    $"\"{Environment.ProcessPath}\"",
                    RegistryValueKind.String);
                StatusText.Text = "已开启开机自启";
            }
            else
            {
                startupKey.DeleteValue(StartupRegistryValueName, throwOnMissingValue: false);
                StatusText.Text = "已关闭开机自启";
            }
        }
        catch (Exception)
        {
            _loadingSettings = true;
            StartupToggle.IsChecked = !enableStartup;
            _loadingSettings = false;
            StatusText.Text = "无法修改开机自启设置";
        }
    }

    private static bool IsCurrentExecutableCommand(string command)
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        return string.Equals(
            command.Trim().Trim('"'),
            executablePath,
            StringComparison.OrdinalIgnoreCase);
    }

    private void ClearAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var entry in Items.ToList())
        {
            if (entry.IsFavorite)
            {
                entry.IsInHistory = false;
            }
            else
            {
                RemoveEntry(entry);
            }
        }

        SaveFavorites();
        ItemsView.Refresh();
        UpdateEmptyState();
        StatusText.Text = "历史记录已清空";
    }

    private void ClipboardList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindVisualParent<TextBox>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        _ = CopyEntryAsync(ClipboardList.SelectedItem as ClipboardEntry, autoPaste: true);
    }

    private void OcrTextBox_PreviewKeyDown(
        object sender,
        System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Delete)
        {
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = CopyEntryAsync(ClipboardList.SelectedItem as ClipboardEntry, autoPaste: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && ClipboardList.SelectedItem is ClipboardEntry entry)
        {
            DeleteEntryFromCurrentView(entry);
            ItemsView.Refresh();
            UpdateEmptyState();
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SearchBox.Focus();
            e.Handled = true;
        }
    }

    private void UpdateEmptyState()
    {
        if (!IsInitialized)
        {
            return;
        }

        EmptyState.Visibility = ItemsView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T? FindVisualParent<T>(DependencyObject? child)
        where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match)
            {
                return match;
            }

            child = VisualTreeHelper.GetParent(child);
        }

        return null;
    }

    private void DeleteEntryFromCurrentView(ClipboardEntry entry)
    {
        if (_activeFilter == "Favorite")
        {
            entry.IsFavorite = false;
            if (!entry.IsInHistory)
            {
                RemoveEntry(entry);
            }

            SaveFavorites();
            StatusText.Text = "已从收藏中删除";
            return;
        }

        if (entry.IsFavorite)
        {
            entry.IsInHistory = false;
            _store.SaveEntry(entry);
        }
        else
        {
            RemoveEntry(entry);
        }

        StatusText.Text = "已从历史记录中删除";
    }

    private void LoadFavorites()
    {
        try
        {
            if (!File.Exists(_favoritesPath))
            {
                return;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_favoritesPath));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    var legacyContent = element.GetString();
                    if (!string.IsNullOrWhiteSpace(legacyContent))
                    {
                        if (!Items.Any(item =>
                                item.Kind == ClipboardEntryKind.Text
                                && item.Content == legacyContent))
                        {
                            Items.Add(new ClipboardEntry(
                                legacyContent,
                                isFavorite: true,
                                isInHistory: false));
                        }
                    }

                    continue;
                }

                var record = element.Deserialize<FavoriteRecord>();
                if (record is null)
                {
                    continue;
                }

                if (record.Kind == ClipboardEntryKind.Image
                    && !string.IsNullOrEmpty(record.ImagePath)
                    && File.Exists(record.ImagePath))
                {
                    if (!Items.Any(item =>
                            item.Kind == ClipboardEntryKind.Image
                            && string.Equals(
                                item.ImagePath,
                                record.ImagePath,
                                StringComparison.OrdinalIgnoreCase)))
                    {
                        Items.Add(ClipboardEntry.CreateImage(
                            record.ImagePath,
                            isFavorite: true,
                            isInHistory: false));
                    }
                }
                else if (record.Kind == ClipboardEntryKind.Text
                         && !string.IsNullOrWhiteSpace(record.Content))
                {
                    if (!Items.Any(item =>
                            item.Kind == ClipboardEntryKind.Text
                            && item.Content == record.Content))
                    {
                        Items.Add(new ClipboardEntry(
                            record.Content,
                            isFavorite: true,
                            isInHistory: false));
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "收藏记录暂时无法读取";
        }
        catch (JsonException)
        {
            StatusText.Text = "收藏记录文件格式异常";
        }
    }

    private void SaveFavorites()
    {
        foreach (var entry in Items)
        {
            _store.SaveEntry(entry);
        }
    }

    private void RemoveEntry(ClipboardEntry entry)
    {
        Items.Remove(entry);
        _store.DeleteEntry(entry);
        if (entry.Kind == ClipboardEntryKind.Image
            && !entry.IsFavorite
            && !string.IsNullOrEmpty(entry.ImagePath)
            && File.Exists(entry.ImagePath)
            && !Items.Any(item => string.Equals(
                item.ImagePath,
                entry.ImagePath,
                StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                File.Delete(entry.ImagePath);
            }
            catch (IOException)
            {
                // The cached image can be cleaned up on a later run.
            }
        }
    }

    private void LoadStoredEntries()
    {
        foreach (var entry in _store.LoadEntries())
        {
            Items.Add(entry);
        }
    }

    private void LoadRetentionSetting()
    {
        _loadingSettings = true;
        RetentionDaysBox.Text = _store.GetRetentionDays().ToString();
        _loadingSettings = false;
    }

    private void PurgeExpiredEntries(bool showStatus)
    {
        var cutoff = DateTime.Now.AddDays(-_store.GetRetentionDays());
        var expired = Items
            .Where(entry => !entry.IsFavorite && entry.CreatedAt < cutoff)
            .ToList();
        foreach (var entry in expired)
        {
            RemoveEntry(entry);
        }

        ItemsView.Refresh();
        UpdateEmptyState();
        if (showStatus)
        {
            StatusText.Text = expired.Count == 0
                ? "没有需要清理的过期记录"
                : $"已清理 {expired.Count} 条过期记录";
        }
    }

    private void MigrateLegacyFavorites()
    {
        if (!File.Exists(_favoritesPath))
        {
            return;
        }

        LoadFavorites();
        SaveFavorites();
        try
        {
            File.Move(_favoritesPath, $"{_favoritesPath}.migrated", overwrite: true);
        }
        catch (IOException)
        {
            // The migration is idempotent because entries are keyed by content.
        }
    }

    private Forms.NotifyIcon CreateNotifyIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 ClipboardManager", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        var icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)
                   ?? System.Drawing.SystemIcons.Application,
            Text = "ClipboardManager - Alt+V",
            Visible = true,
            ContextMenuStrip = menu
        };
        icon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
        return icon;
    }

    private void ShowFromHotkey()
    {
        var ownHandle = new WindowInteropHelper(this).Handle;
        var foreground = GetForegroundWindow();
        if (foreground != ownHandle)
        {
            _previousForegroundWindow = foreground;
        }

        ShowAndActivate();
    }

    private void ShowFromTray()
    {
        _previousForegroundWindow = IntPtr.Zero;
        ShowAndActivate();
    }

    private void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        SearchBox.Focus();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        Hide();
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }
        else
        {
            DragMove();
        }
    }

    private void WindowControls_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern void keybd_event(
        byte virtualKey,
        byte scanCode,
        uint flags,
        UIntPtr extraInfo);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int attributeValue,
        int attributeSize);
}

public enum ClipboardEntryKind
{
    Text,
    Image
}

public sealed record FavoriteRecord(
    ClipboardEntryKind Kind,
    string Content,
    string? ImagePath);

public sealed class ClipboardEntry : INotifyPropertyChanged
{
    private bool _isFavorite;
    private bool _isInHistory;
    private ImageSource? _imageSource;

    public ClipboardEntry(
        string content,
        bool isFavorite = false,
        bool isInHistory = true,
        ClipboardEntryKind kind = ClipboardEntryKind.Text,
        string? imagePath = null,
        DateTime? createdAt = null,
        DateTime? favoriteAt = null,
        string? ocrText = null)
    {
        Content = content;
        CreatedAt = createdAt ?? DateTime.Now;
        _isFavorite = isFavorite;
        _isInHistory = isInHistory;
        Kind = kind;
        ImagePath = imagePath;
        FavoriteAt = favoriteAt ?? (isFavorite ? CreatedAt : null);
        _ocrText = ocrText;
    }

    public string Content { get; }
    public DateTime CreatedAt { get; private set; }
    public ClipboardEntryKind Kind { get; }
    public string? ImagePath { get; }
    public DateTime? FavoriteAt { get; private set; }
    public string FavoriteDateLabel =>
        FavoriteAt is null ? string.Empty : $"收藏于 {FavoriteAt:yyyy-MM-dd}";
    public string TypeLabel => Kind == ClipboardEntryKind.Image ? "图片" : "文本";
    public string SearchText =>
        Kind == ClipboardEntryKind.Image
            ? $"图片 image png {OcrText}"
            : Content;

    private string? _ocrText;
    public string? OcrText
    {
        get => _ocrText;
        set
        {
            if (_ocrText == value)
            {
                return;
            }

            _ocrText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OcrText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasOcrText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SearchText)));
        }
    }

    public bool HasOcrText => !string.IsNullOrWhiteSpace(OcrText);

    public ImageSource? ImageSource
    {
        get
        {
            if (_imageSource is not null
                || Kind != ClipboardEntryKind.Image
                || string.IsNullOrEmpty(ImagePath)
                || !File.Exists(ImagePath))
            {
                return _imageSource;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(ImagePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            _imageSource = bitmap;
            return _imageSource;
        }
    }

    public static ClipboardEntry CreateImage(
        string imagePath,
        bool isFavorite = false,
        bool isInHistory = true) =>
        new(
            content: string.Empty,
            isFavorite,
            isInHistory,
            ClipboardEntryKind.Image,
            imagePath);

    public string Preview
    {
        get
        {
            if (Kind == ClipboardEntryKind.Image)
            {
                return "剪贴板图片";
            }

            var singleLine = Content.ReplaceLineEndings("  ");
            return singleLine.Length <= 180 ? singleLine : $"{singleLine[..180]}...";
        }
    }

    public string RelativeTime
    {
        get
        {
            var elapsed = DateTime.Now - CreatedAt;
            if (elapsed.TotalSeconds < 60)
            {
                return "刚刚";
            }

            if (elapsed.TotalMinutes < 60)
            {
                return $"{(int)elapsed.TotalMinutes} 分钟前";
            }

            if (elapsed.TotalHours < 24)
            {
                return $"{(int)elapsed.TotalHours} 小时前";
            }

            return CreatedAt.ToString("MM-dd HH:mm");
        }
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value)
            {
                return;
            }

            _isFavorite = value;
            FavoriteAt = value ? FavoriteAt ?? DateTime.Now : null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoriteAt)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoriteDateLabel)));
        }
    }

    public bool IsInHistory
    {
        get => _isInHistory;
        set
        {
            if (_isInHistory == value)
            {
                return;
            }

            _isInHistory = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsInHistory)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string EntryKey =>
        Kind == ClipboardEntryKind.Image
            ? $"image:{ImagePath?.ToUpperInvariant()}"
            : $"text:{Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Content)))}";

    public void MarkCaptured()
    {
        IsInHistory = true;
        CreatedAt = DateTime.Now;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RelativeTime)));
    }
}
