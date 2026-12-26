using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CodexHistory;

public partial class MainWindow : Window
{
    private Inventory inventory = new([], "");
    private Reading? reading;
    private CancellationTokenSource? currentRead;
    private bool refreshing;
    private bool rebuilding;
    private bool inIndexOnly;
    private List<ProjectFolder> visibleGroups = [];
    private readonly Dictionary<string, bool> expandedFolders = new(StringComparer.OrdinalIgnoreCase);
    private string summary = "";
    private readonly string root;
    private readonly string preferencePath;
    private readonly DesktopMonitor desktop;
    private readonly DispatcherTimer desktopTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool checkingDesktop;
    private bool repairPending;
    private DesktopState desktopState;
    private bool restartNeeded;
    private Appearance appearance;
    private bool? dark;
    private readonly DispatcherTimer resetStatus = new() { Interval = TimeSpan.FromSeconds(3) };
    // The highlighted row controls the reader. Batch actions use the checkboxes only.
    private ChatRow? PreviewRow => ChatList.SelectedItem as ChatRow;
    private Chat? Selected => PreviewRow?.Chat;

    public MainWindow() : this(HistoryStore.Home, Themes.PreferencePath) { }

    public MainWindow(string root, string preferencePath)
    {
        this.root = root;
        this.preferencePath = preferencePath;
        desktop = new(root, preferencePath);
        appearance = Themes.Load(preferencePath);
        InitializeComponent();
        UpdateAppearance();
        var selected = appearance switch
        {
            Appearance.Dark => DarkTheme,
            Appearance.Light => LightTheme,
            _ => SystemTheme
        };
        selected.IsChecked = true;
        Closing += WaitForOperationOnClose;
        desktopTimer.Tick += async (_, _) => await CheckDesktop();
        SystemEvents.UserPreferenceChanged += SystemSettingChanged;
        resetStatus.Tick += (_, _) => { resetStatus.Stop(); Status.Text = summary; };
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= SystemSettingChanged;
            currentRead?.Cancel();
            resetStatus.Stop();
            desktopTimer.Stop();
        };
    }

    private void SystemSettingChanged(object sender, UserPreferenceChangedEventArgs args)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (appearance == Appearance.System && IsLoaded) UpdateAppearance();
        });
    }

    private void UpdateAppearance()
    {
        bool useDark = Themes.IsDark(appearance);
        if (useDark == dark) return;
        // Changing the Fluent theme rebuilds scroll content even when the list itself survives.
        var positions = new[] { ChatList, Messages }
            .Where(list => list.IsVisible)
            .Select(list => list.Template.FindName("PART_ScrollViewer", list))
            .OfType<ScrollViewer>()
            .Where(view => view.VerticalOffset > 0)
            .Select(view => (view, offset: view.VerticalOffset, atEnd: view.ScrollableHeight - view.VerticalOffset < 1))
            .ToArray();
        Themes.Apply(this, useDark);
        dark = useDark;
        if (positions.Length == 0) return;
        Dispatcher.InvokeAsync(() =>
        {
            foreach (var (view, offset, atEnd) in positions)
            {
                if (atEnd) view.ScrollToEnd();
                else view.ScrollToVerticalOffset(offset);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ChooseTheme(object sender, RoutedEventArgs args)
    {
        if (!IsLoaded) return;
        appearance = sender == LightTheme ? Appearance.Light :
                     sender == DarkTheme ? Appearance.Dark : Appearance.System;
        UpdateAppearance();
        try { Themes.Save(preferencePath, appearance); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CountLabel.Text = "主题仅在本次生效";
            CountLabel.ToolTip = "无法保存外观偏好，请检查本地应用数据目录的写入权限。";
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        desktopTimer.Start();
        await Task.WhenAll(CheckDesktop(), RefreshHistory());
    }

    private async Task CheckDesktop(bool repaired = false)
    {
        repairPending |= repaired;
        if (checkingDesktop) return;
        checkingDesktop = true;
        try
        {
            do
            {
                bool record = repairPending;
                repairPending = false;
                var state = await Task.Run(() =>
                {
                    if (record) desktop.RecordRepair();
                    return desktop.Check();
                });
                desktopState = state;
                DesktopStatus.Text = state switch
                {
                    DesktopState.Running => "桌面版运行中",
                    DesktopState.Stopped => "桌面版未运行",
                    DesktopState.RestartRequired => "桌面版待重启",
                    _ => "桌面版状态未知"
                };
                RestartText.Text = state == DesktopState.Unknown
                    ? "无法确认桌面版状态。如仍无法续聊，请完全退出并重新打开 Codex。"
                    : "修复后桌面版仍在运行。请完全退出 Codex（包括托盘），再重新打开。";
                restartNeeded = state == DesktopState.RestartRequired ||
                    state == DesktopState.Unknown && desktop.HasRepair;
                UpdateRestartNotice();
            } while (repairPending);
        }
        finally { checkingDesktop = false; }
    }

    private bool OnHome => RepairPage.Visibility == Visibility.Visible;

    private void UpdateRestartNotice()
    {
        RestartBanner.Visibility = restartNeeded && !OnHome ? Visibility.Visible : Visibility.Collapsed;
        HomeRestart.Visibility = restartNeeded ? Visibility.Visible : Visibility.Collapsed;
        RepairNote.Visibility = restartNeeded ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Navigate(object sender, RoutedEventArgs args)
    {
        if (operationStop != null || DeleteOverlay.IsVisible) return;
        bool home = sender == HomeButton;
        if (home == OnHome) return;
        ResizeForPage(home);
        RepairPage.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        AdvancedPage.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        UpdateRestartNotice();
        if (home) AdvancedButton.Focus();
        else Query.Focus();
    }

    private void UpdateHome()
    {
        int indexed = inventory.Chats.Count(ProviderReview.Eligible);
        int missing = inventory.Chats.Count(c => c.Section == ChatSection.Unindexed);
        bool ready = !refreshing && indexAvailable && operationStop == null;
        QuickProvider.IsEnabled = ready && indexed > 0;
        QuickIndex.IsEnabled = ready && missing > 0;
        AdvancedButton.IsEnabled = operationStop == null;
        RepairSummary.Text = refreshing ? "正在读取本地会话…" : !indexAvailable ? "暂时无法核实索引，请按 F5 重试" :
            $"共 {indexed + missing} 条本地会话  ·  已索引 {indexed} 条";
        MissingHeading.Text = refreshing || !indexAvailable ? "未索引会话" : $"未索引会话 · {missing} 条";
        RepairNote.Text = inventory.Notice.Length > 0 ? inventory.Notice :
            "F5 刷新  ·  仅索引记录不参与修复  ·  可在高级选项中选择部分会话";
    }

    private async void QuickIndexClick(object sender, RoutedEventArgs args)
    {
        var all = inventory.Chats.Where(c => c.Section == ChatSection.Unindexed).ToList();
        await RunBatch("恢复索引", all, (progress, stop) =>
            HistoryOperations.RunAsync(root, all, HistoryAction.Index, progress, stop), checkRestart: true);
    }

    private async void RefreshClick(object sender, RoutedEventArgs args) => await RefreshHistory();

    private async Task RefreshHistory()
    {
        if (refreshing || operationStop != null) return;
        refreshing = true;
        UpdateHome();
        Refresh.IsEnabled = false;
        Actions.IsEnabled = false;
        CountLabel.Text = "正在读取本地记录…";
        try
        {
            var scanned = await Task.Run(() => HistoryStore.Scan(root));
            // A busy or unreadable database cannot establish that a previously indexed chat is missing.
            indexAvailable = !scanned.IndexReadFailed;
            var updated = scanned.IndexReadFailed && inventory.Chats.Count > 0 && !inventory.IndexReadFailed
                ? inventory with { Notice = scanned.Notice }
                : scanned;
            ShowInventory(updated);
        }
        catch (Exception ex)
        {
            indexAvailable = false;
            CountLabel.Text = "读取失败，按 F5 重试";
            CountLabel.ToolTip = ex.Message;
        }
        finally
        {
            Refresh.IsEnabled = true;
            refreshing = false;
            UpdateHome();
            Actions.IsEnabled = indexAvailable;
        }
    }

    private void ShowInventory(Inventory updated)
    {
        inventory = updated;
        UnindexedName.Text = inventory.IndexReadFailed ? "待核实" : "未索引";
        UnindexedCount.Text = inventory.Chats.Count(c => c.Section == ChatSection.Unindexed).ToString();
        IndexOnlyCount.Text = inventory.Chats.Count(c => c.Section == ChatSection.IndexOnly).ToString();
        Unindexed.ToolTip = inventory.IndexReadFailed ? "暂时无法核实本地文件的索引状态" : "有本地正文，但当前 Codex 主索引中没有记录";
        ApplyFilter();
    }

    private void TabChanged(object sender, RoutedEventArgs args)
    {
        if (IsLoaded) ApplyFilter();
    }

    private void ClearSearch(object sender, RoutedEventArgs args)
    {
        Query.Clear();
        Query.Focus();
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        if (!IsLoaded) return;
        Hint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearQuery.Visibility = Query.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var previewId = Selected?.Id;
        var marked = Rows.Where(r => r.IsMarked).Select(r => r.Chat.Id).ToHashSet();
        var words = Query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var section = IndexOnly.IsChecked == true ? ChatSection.IndexOnly :
                      Unindexed.IsChecked == true ? ChatSection.Unindexed :
                      Agents.IsChecked == true ? ChatSection.Agents :
                      Archived.IsChecked == true ? ChatSection.Archived : ChatSection.Active;
        bool only = section == ChatSection.IndexOnly;
        if (only != inIndexOnly)
        {
            Multi = showChosen = false;
            inIndexOnly = only;
        }
        WelcomeTitle.Text = only ? "仅索引记录" : "选择一条会话";
        WelcomeHint.Text = only ? "点标题查看来源，多选可清理本地旧索引和缓存" : "在这里阅读原文，或在 Codex 中打开";
        Hint.Text = only ? "搜标题、项目、来源、摘要或 ID" : "搜项目、标题、目录、提供方或 ID";
        // Short numbers in a multiword project name should not match random parts of a session UUID.
        bool Matches(Chat c, string word) => word.StartsWith("provider:", StringComparison.OrdinalIgnoreCase)
            ? c.Provider.Equals(word[9..], StringComparison.OrdinalIgnoreCase)
            : c.Matches(word) || (words.Length == 1 || word.Length >= 4)
            && c.Id.ToString().Contains(word, StringComparison.OrdinalIgnoreCase);
        var matches = inventory.Chats.Where(c => c.Section == section
            && words.All(word => Matches(c, word))).ToList();
        bool grouped = ProjectView.IsChecked == true;
        if (grouped) matches = matches.OrderBy(c => c.Project.Order).ToList();
        var rows = matches.Select(c => new ChatRow(c, marked.Contains(c.Id))).ToList();
        var previous = rows.FirstOrDefault(r => r.Chat.Id == previewId);
        var view = new ListCollectionView(rows);
        visibleGroups = grouped ? matches.Select(c => c.Project).Distinct().ToList() : [];
        if (grouped)
        {
            for (int i = 0; i < visibleGroups.Count; i++)
            {
                var project = visibleGroups[i];
                project.Expanded = words.Length > 0 || project == previous?.Chat.Project ||
                    expandedFolders.GetValueOrDefault(project.Key, i < 3);
            }
            view.GroupDescriptions.Add(new PropertyGroupDescription("Chat.Project"));
        }
        UpdateGroupButton();
        rebuilding = true;
        try
        {
            ChatList.ItemsSource = view;
            ChatList.SelectedItem = previous;
        }
        finally { rebuilding = false; }
        UpdateSelection();
        if (previous != null) ChatList.ScrollIntoView(previous);
        else if (ChatList.IsVisible && ChatList.Template.FindName("PART_ScrollViewer", ChatList) is ScrollViewer viewer) viewer.ScrollToTop();
        EmptyList.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string label = section switch
        {
            ChatSection.Unindexed => "条未索引记录",
            ChatSection.IndexOnly => "条仅索引记录",
            ChatSection.Agents => "条子任务",
            ChatSection.Archived => "条归档会话",
            _ => "条会话"
        };
        EmptyList.Text = words.Length > 0 ? "此标签下没有匹配的记录" :
            section == ChatSection.Unindexed ? "没有未索引的记录" : "此标签下暂无记录";
        string count = grouped ? $"{visibleGroups.Count} 组  ·  {matches.Count} {label}" : $"{matches.Count} {label}";
        CountLabel.Text = inventory.Notice.Length == 0 ? count : inventory.Notice;
        CountLabel.ToolTip = $"{inventory.Notice}\n{root}".Trim();
    }

    private void SetExpanded(ProjectFolder project, bool expanded)
    {
        project.Expanded = expanded;
        if (string.IsNullOrWhiteSpace(Query.Text)) expandedFolders[project.Key] = expanded;
    }

    private void ToggleProject(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton { DataContext: CollectionViewGroup { Name: ProjectFolder project } } button)
            SetExpanded(project, button.IsChecked == true);
        UpdateGroupButton();
    }

    private void UpdateGroupButton()
    {
        ToggleAll.Visibility = ProjectView.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ToggleAll.IsEnabled = visibleGroups.Count > 0;
        bool collapse = visibleGroups.Any(p => p.Expanded);
        ToggleAll.ToolTip = collapse ? "全部折叠" : "全部展开";
        AllIcon.Text = collapse ? "\uE70E" : "\uE70D";
    }

    private void ToggleAllGroups(object sender, RoutedEventArgs args)
    {
        bool expand = !visibleGroups.Any(p => p.Expanded);
        foreach (var project in visibleGroups) SetExpanded(project, expand);
        UpdateGroupButton();
    }

    private void SelectChat(object sender, SelectionChangedEventArgs args)
    {
        if (rebuilding) return;
        showChosen = false;
        UpdateSelection();
    }

    private void ShowIndexInfo(Chat chat)
    {
        if (chat.Info is not { } info) return;
        IndexPanel.DataContext = chat;
        IndexMode.Text = chat.CanCleanIndex ? "仅索引  ·  可清理本地记录" : "仅索引  ·  受保护";
        IndexCopy.Content = "复制 ID";
        IndexExplanation.Text = info.ChatGpt
            ? "这是 ChatGPT 目录记录，本机未找到对应的会话文件。"
            : "未找到本地会话文件。仅凭索引无法恢复完整对话。";
        var fields = new List<KeyValuePair<string, string>>();
        void Add(string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(label, value));
        }
        Add("来源", info.Sources);
        Add("更新时间", chat.UpdatedLabel);
        Add("项目", chat.Project.Label);
        Add("工作目录", chat.Directory);
        Add("提供方", chat.Provider);
        Add("会话 ID", chat.Id.ToString());
        Add("索引中的路径", info.RecordedPath);
        IndexFields.ItemsSource = fields;
        IndexExcerpt.Text = info.Excerpt;
        ExcerptPanel.Visibility = info.Excerpt.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        IndexScroll.ScrollToHome();
    }

    private void CopyIndexId(object sender, RoutedEventArgs args)
    {
        if (Selected is not { File: null } chat) return;
        try
        {
            Clipboard.SetText(chat.Id.ToString());
            IndexCopy.Content = "已复制 ID";
        }
        catch (System.Runtime.InteropServices.COMException) { IndexCopy.Content = "点击重试"; }
    }

    private async void ReadSelectedChat()
    {
        currentRead?.Cancel();
        resetStatus.Stop();
        reading = null;
        Messages.ItemsSource = null;
        FindBar.Visibility = Visibility.Collapsed;
        Find.Clear();
        var chat = Selected;
        Detail.DataContext = chat;
        if (IndexPanel.DataContext != null && chat is not { File: null })
        {
            IndexPanel.DataContext = null;
            IndexFields.ItemsSource = null;
            IndexExcerpt.Clear();
        }
        if (chat == null) return;
        if (chat.File == null)
        {
            ShowIndexInfo(chat);
            return;
        }
        NotIndexed.Visibility = chat.Indexed ? Visibility.Collapsed : Visibility.Visible;
        NotIndexed.Text = inventory.IndexReadFailed ? "索引暂时无法读取，请按 F5 重新核实。" :
            "这条记录在本地保存，可以恢复索引或直接归档。";
        CopyTextButton.IsEnabled = false;
        Status.Text = summary = $"{chat.Updated:yyyy-MM-dd HH:mm}";
        Status.ToolTip = chat.Id.ToString();
        EmptyMessages.Visibility = Visibility.Visible;
        EmptyMessages.Text = "正在读取对话…";
        using var pending = new CancellationTokenSource();
        currentRead = pending;
        try
        {
            var result = await Task.Run(() => Transcript.Read(chat.File, pending.Token));
            if (pending.IsCancellationRequested) return;
            reading = result;
            CopyTextButton.IsEnabled = result.Messages.Count > 0;
            summary = $"{chat.Updated:yyyy-MM-dd HH:mm}   ·   {result.Messages.Count} 条消息";
            if (result.Skipped > 0) summary += $"   ·   跳过 {result.Skipped} 条记录";
            Status.Text = summary;
            RenderMessages();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (pending.IsCancellationRequested) return;
            EmptyMessages.Text = "暂时无法读取这份记录。按 F5 刷新后重试。";
            Status.Text = "读取失败";
            Status.ToolTip = ex.Message;
        }
        finally
        {
            if (currentRead == pending) currentRead = null;
        }
    }

    private void RenderMessages()
    {
        if (reading == null) return;
        string query = Find.Text.Trim();
        var list = query.Length == 0 ? reading.Messages :
            reading.Messages.Where(m => m.Text.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        Messages.ItemsSource = list;
        FindCount.Text = $"{list.Count} 条";
        EmptyMessages.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessages.Text = query.Length == 0 ? "这份记录中没有可显示的文字消息" : "没有匹配的消息";
        if (list.Count > 0) Messages.ScrollIntoView(list[0]);
    }

    private void FilterMessages(object sender, TextChangedEventArgs args) => RenderMessages();
    private void ShowFind(object sender, RoutedEventArgs args)
    {
        FindBar.Visibility = Visibility.Visible;
        Find.Focus();
        Find.SelectAll();
    }

    private void CloseFind(object sender, RoutedEventArgs args)
    {
        Find.Clear();
        FindBar.Visibility = Visibility.Collapsed;
        ChatList.Focus();
    }

    private void ScrollText(object sender, MouseWheelEventArgs args)
    {
        for (var node = VisualTreeHelper.GetParent((TextBox)sender); node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer viewer) continue;
            args.Handled = true;
            viewer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
                               { RoutedEvent = Mouse.MouseWheelEvent });
            break;
        }
    }

    private void MessageScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.OriginalSource is not ScrollViewer viewer || viewer.TemplatedParent != Messages) return;
        JumpToEnd.Visibility = viewer.ScrollableHeight - viewer.VerticalOffset > 4
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GoToEnd(object sender, RoutedEventArgs args)
    {
        if (Messages.Template.FindName("PART_ScrollViewer", Messages) is ScrollViewer viewer)
            viewer.ScrollToEnd();
    }

    private void Flash(string text)
    {
        resetStatus.Stop();
        Status.Text = text;
        resetStatus.Start();
    }

    private void Copy(string text, string success)
    {
        try
        {
            Clipboard.SetText(text);
            Flash(success);
        }
        catch (System.Runtime.InteropServices.COMException) { Flash("剪贴板正忙，请重试"); }
    }

    private void CopyLink(object sender, RoutedEventArgs args)
    {
        if (Selected is { } chat) Copy(chat.LocalLink, "已复制本机会话链接");
    }

    private void CopyText(object sender, RoutedEventArgs args)
    {
        if (reading == null) return;
        var text = string.Join("\r\n\r\n", reading.Messages.Select(m => $"{m.Role}  {m.Time}\r\n{m.Text}"));
        Copy(text, "已复制这条会话的文字");
    }

    private void CopyMessage(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: Message message }) Copy(message.Text, "已复制这条消息");
    }

    private void OpenFromList(object sender, MouseButtonEventArgs args)
    {
        if (Multi || operationStop != null) return;
        if (args.OriginalSource is DependencyObject target &&
            ItemsControl.ContainerFromElement(ChatList, target) is ListBoxItem { DataContext: ChatRow })
            OpenChat(sender, args);
    }

    private void OpenChat(object sender, RoutedEventArgs args)
    {
        if (Multi || operationStop != null || Selected is not { File: not null } chat) return;
        try
        {
            Process.Start(new ProcessStartInfo(chat.LocalLink) { UseShellExecute = true });
            Flash("已请求 Codex 打开会话");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Flash("无法启动 Codex，请检查桌面版安装");
        }
    }

    private async void HandleKey(object sender, KeyEventArgs args)
    {
        if (DeleteOverlay.IsVisible)
        {
            if (args.Key == Key.Escape)
            {
                CloseDeleteReview();
                args.Handled = true;
            }
            return;
        }
        if (operationStop != null) return;
        if (args.Key == Key.F5) await RefreshHistory();
        else if (OnHome) return;
        else if (args.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Query.Focus();
            Query.SelectAll();
        }
        else if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && Detail.IsVisible) ShowFind(sender, args);
        else if (args.Key == Key.Escape && FindBar.IsVisible) CloseFind(sender, args);
        else if (args.Key == Key.Escape && Query.IsKeyboardFocusWithin) ClearSearch(sender, args);
        else if (args.Key == Key.Escape && showChosen) ToggleChosen(sender, args);
        else if (args.Key == Key.Escape && Multi) ToggleMulti(sender, args);
        else if (args.Key == Key.Enter && Query.IsKeyboardFocusWithin && ChatList.Items.Count > 0)
        {
            Preview((ChatRow)ChatList.Items[0]);
            ChatList.Focus();
        }
        else if (args.Key == Key.Space && Multi && Keyboard.FocusedElement is ListBoxItem { DataContext: ChatRow row })
        {
            row.IsMarked = !row.IsMarked;
            UpdateSelection();
        }
        else if (args.Key == Key.Enter && ChatList.IsKeyboardFocusWithin && Keyboard.FocusedElement is not ToggleButton)
        {
            if (Multi && PreviewRow is { } rowToRead) Preview(rowToRead);
            else OpenChat(sender, args);
        }
        else return;
        args.Handled = true;
    }
}
