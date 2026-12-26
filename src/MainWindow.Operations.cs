using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CodexHistory;

public sealed class ChatRow(Chat chat, bool marked) : INotifyPropertyChanged
{
    public Chat Chat { get; } = chat;
    public bool IsMarked
    {
        get => marked;
        set
        {
            if (marked == value) return;
            marked = value;
            PropertyChanged?.Invoke(this, new(nameof(IsMarked)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    private bool Multi { get; set; }
    private bool showChosen;
    private IEnumerable<ChatRow> Rows => ChatList.Items.Cast<ChatRow>();
    private List<Chat> Targets() => Multi
        ? Rows.Where(r => r.IsMarked).Select(r => r.Chat).ToList()
        : Selected is { } chat ? [chat] : [];
    private CancellationTokenSource? operationStop;
    private DeleteReview? deleteReview;
    private IndexCleanupReview? cleanupReview;
    private ProviderReview? providerReview;
    private bool preparingDelete;
    private bool closeAfterOperation;
    private bool indexAvailable;

    private void ToggleMulti(object sender, RoutedEventArgs args)
    {
        if (operationStop != null) return;
        Multi = !Multi;
        showChosen = false;
        MarkAll(false);
    }

    private void MarkAll(bool value)
    {
        foreach (var row in Rows) row.IsMarked = value;
        UpdateSelection();
    }

    private void SelectResults(object sender, RoutedEventArgs args) => MarkAll(true);
    private void ClearSelection(object sender, RoutedEventArgs args) => MarkAll(false);
    private void MarkChanged(object sender, RoutedEventArgs args) => UpdateSelection();
    private void DeselectChat(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: Chat chat }) return;
        var row = Rows.FirstOrDefault(r => r.Chat.Id == chat.Id);
        if (row != null) row.IsMarked = false;
        UpdateSelection();
    }

    private void ToggleChosen(object sender, RoutedEventArgs args)
    {
        showChosen = !showChosen;
        UpdateSelection();
    }

    private void PreviewChosen(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: Chat chat } &&
            Rows.FirstOrDefault(r => r.Chat.Id == chat.Id) is { } row) Preview(row);
    }

    private void Preview(ChatRow row)
    {
        row.Chat.Project.Expanded = true;
        UpdateGroupButton();
        if (PreviewRow != row) ChatList.SelectedItem = row;
        else if (showChosen)
        {
            showChosen = false;
            UpdateSelection();
        }
        ChatList.ScrollIntoView(row);
    }

    private void ClickTitle(object sender, MouseButtonEventArgs args)
    {
        // Clicking the highlighted title again does not raise SelectionChanged.
        if (showChosen && sender is FrameworkElement { DataContext: Chat chat } && chat == Selected)
            ToggleChosen(sender, args);
    }

    private void UpdateSelection()
    {
        var chosen = Targets();
        int count = chosen.Count;
        if (!ReferenceEquals(Detail.DataContext, Selected)) ReadSelectedChat();
        if (count == 0 || Selected == null) showChosen = false;
        SelectionTools.Visibility = MarkPreview.Visibility = MarkIndex.Visibility = Multi ? Visibility.Visible : Visibility.Collapsed;
        OpenInCodex.Visibility = Multi ? Visibility.Collapsed : Visibility.Visible;
        BatchPanel.Visibility = Multi && (Selected == null || showChosen) ? Visibility.Visible : Visibility.Collapsed;
        BackToChat.Visibility = showChosen ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = Selected?.File != null && !showChosen ? Visibility.Visible : Visibility.Collapsed;
        IndexPanel.Visibility = Selected is { File: null } && !showChosen ? Visibility.Visible : Visibility.Collapsed;
        Welcome.Visibility = !Multi && Selected == null ? Visibility.Visible : Visibility.Collapsed;
        MultiButton.Content = Multi ? "完成" : "多选";
        MultiButton.ToolTip = inIndexOnly ? "批量清理旧索引和目录缓存" : "批量恢复索引、归档或取消归档";
        MultiButton.IsEnabled = Multi || ChatList.Items.Count > 0;
        ClearChoices.IsEnabled = count > 0;
        ChooseAll.Content = $"全选 {ChatList.Items.Count} 条";
        ChooseAll.IsEnabled = count < ChatList.Items.Count;
        ChoiceCount.Text = $"已选 {count} 条";
        ViewChoices.IsEnabled = count > 0 && Selected != null;
        ViewChoices.ToolTip = showChosen ? "返回会话" : "查看已选清单";
        ChosenChats.ItemsSource = Multi ? chosen : null;
        BatchHeading.Text = count == 0 ? "先看内容，再勾选记录" : $"已选 {count} 条记录";
        BatchDescription.Text = count == 0 ? inIndexOnly ? "点左侧标题核对摘要和来源，再勾选要清理的记录。" :
            "点左侧标题阅读对话，勾选复选框加入批量操作。" :
            "点击标题查看内容，点 × 移出清单。搜索后只保留匹配的勾选。";
        Actions.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Actions.IsEnabled = indexAvailable && !refreshing && operationStop == null;

        void SetAction(Button button, HistoryAction action, string title)
        {
            int eligible = chosen.Count(chat => HistoryOperations.AppliesTo(chat, action));
            button.Visibility = eligible == 0 ? Visibility.Collapsed : Visibility.Visible;
            button.Content = Multi ? $"{title} {eligible}" : title;
        }
        SetAction(RestoreIndex, HistoryAction.Index, "恢复索引");
        SetAction(ArchiveButton, HistoryAction.Archive, "归档");
        SetAction(UnarchiveButton, HistoryAction.Unarchive, "取消归档");
        SetAction(DeleteButton, HistoryAction.Delete, "永久删除");
        CheckProvider.Visibility = count > 0 && chosen.All(ProviderReview.Eligible)
            ? Visibility.Visible : Visibility.Collapsed;
        int cleanable = inIndexOnly ? chosen.Count(c => c.CanCleanIndex) : 0;
        CleanupButton.Visibility = cleanable > 0 ? Visibility.Visible : Visibility.Collapsed;
        CleanupButton.Content = Multi ? $"清理索引 {cleanable}" : "清理索引";
        string previewStatus = Multi && !showChosen && PreviewRow is { } row
            ? row.IsMarked ? "当前会话已勾选。" : "当前会话未勾选。"
            : "";
        OperationHint.Text = !indexAvailable ? "请按 F5 重新读取索引。" :
            inIndexOnly ? previewStatus + (cleanable == 0 ? "受保护的索引只能查看。" :
                count > cleanable ? $"跳过 {count - cleanable} 条受保护记录。清理不备份。" : "仅清理本地旧索引和缓存，不备份。") :
            previewStatus + (DeleteButton.Visibility == Visibility.Visible
                ? "永久删除会影响关联子任务，无法撤销。" : "关联子任务可能一同归档或恢复。");
    }

    private async void RepairClick(object sender, RoutedEventArgs args) => await Perform(HistoryAction.Index, "恢复索引");
    private async void ArchiveClick(object sender, RoutedEventArgs args) => await Perform(HistoryAction.Archive, "归档");
    private async void UnarchiveClick(object sender, RoutedEventArgs args) => await Perform(HistoryAction.Unarchive, "取消归档");

    private async void ReviewClick(object sender, RoutedEventArgs args)
    {
        bool cleanup = sender == CleanupButton;
        bool quick = sender == QuickProvider;
        bool provider = quick || sender == CheckProvider;
        if (!provider && (cleanup ? !inIndexOnly : Archived.IsChecked != true)) return;
        if (!indexAvailable || refreshing || operationStop != null || preparingDelete || DeleteOverlay.IsVisible) return;
        var chosen = quick ? inventory.Chats.Where(ProviderReview.Eligible).ToList() : Targets();
        var selection = cleanup ? chosen.Where(c => c.CanCleanIndex).ToList() : chosen;
        if (selection.Count == 0) return;
        preparingDelete = true;
        Workspace.IsEnabled = false;
        AcceptDelete.IsChecked = false;
        ReviewIcon.Visibility = provider ? Visibility.Collapsed : Visibility.Visible;
        ConfirmDelete.SetResourceReference(BackgroundProperty, provider ? "Accent" : "DangerFill");
        if (provider) ConfirmDelete.SetResourceReference(ForegroundProperty, "OnAccent");
        else ConfirmDelete.Foreground = System.Windows.Media.Brushes.White;
        AcceptDelete.Content = provider ? "我已核对目标，了解续聊时可能发送历史内容" : "我已核对清单，了解删除无法撤销";
        AcceptDelete.Visibility = ConfirmDelete.Visibility = DeleteWarning.Visibility = Visibility.Collapsed;
        DeleteHeading.Text = cleanup ? "正在核对本地记录…" : "正在核对归档会话…";
        DeleteSummary.Text = cleanup ? "检查正文文件、主索引和缓存来源" : "检查主索引、归档文件和关联子任务";
        if (provider)
        {
            DeleteHeading.Text = "正在检查提供商…";
            DeleteSummary.Text = "读取 Codex 默认配置，核对正文、主索引和桌面缓存";
        }
        if (quick) ExpandForReview();
        DeleteOverlay.Visibility = Visibility.Visible;
        CancelDelete.Focus();
        try
        {
            if (provider)
            {
                var prepared = await Task.Run(() => ProviderReview.Prepare(root, selection));
                if (!IsLoaded || !DeleteOverlay.IsVisible) return;
                providerReview = prepared;
                int changes = prepared.Targets.Count;
                DeleteList.ItemsSource = prepared.Entries;
                DeleteHeading.Text = quick ? "修复已索引会话的供应商" : "提供商检查";
                DeleteSummary.Text = $"默认提供商 {prepared.Provider}  ·  待切换 {changes} 条  ·  一致 {selection.Count - changes - prepared.Blocked} 条  ·  无法核对 {prepared.Blocked} 条";
                if (changes == 0) return;
                DeleteWarning.Text = quick
                    ? $"将全部待修复项切换到 {prepared.Provider}，包括仍可用的其他供应商。请先关闭目标会话。之后续聊时，历史内容可能发送给该供应商。"
                    : "提供商不同仍可能正常续聊。请先关闭目标会话。切换会原地更新本地记录，保留 ID，不切换账号。之后续聊时，历史内容可能发送给目标提供商。";
                if (desktopState is DesktopState.Running or DesktopState.RestartRequired)
                    DeleteWarning.Text += "\n检测到桌面版正在运行，修复后请重启 Codex。";
                ConfirmDelete.Content = quick ? $"确认修复 {changes} 条" : $"切换 {changes} 条";
            }
            else if (cleanup)
            {
                var prepared = await Task.Run(() => IndexCleanupReview.Prepare(root, selection));
                if (!IsLoaded || !DeleteOverlay.IsVisible) return;
                cleanupReview = prepared;
                DeleteList.ItemsSource = prepared.Entries;
                DeleteHeading.Text = $"清理 {selection.Count} 条会话的本地索引？";
                DeleteWarning.Text = "将移除本地旧索引和缓存中的标题、摘录等信息。不创建备份，无法撤销。\n正文和云端聊天会保留。缓存可能再次同步。";
                DeleteSummary.Text = $"涉及 {prepared.RowCount} 条本地记录" +
                    (selection.Count < chosen.Count ? $"  ·  跳过 {chosen.Count - selection.Count} 条受保护记录" : "");
                ConfirmDelete.Content = $"清理 {selection.Count} 条";
            }
            else
            {
                var prepared = await Task.Run(() => DeleteReview.Prepare(root, selection));
                if (!IsLoaded || !DeleteOverlay.IsVisible) return;
                deleteReview = prepared;
                DeleteList.ItemsSource = prepared.Entries;
                DeleteHeading.Text = $"永久删除 {prepared.Targets.Count} 条归档会话？";
                DeleteWarning.Text = "Codex 会一并删除关联子任务，且可能影响关联的侧边聊天。删除后无法恢复。";
                DeleteSummary.Text = $"已选 {prepared.Targets.Count} 条会话  ·  检测到 {prepared.ChildCount} 条关联子任务";
                ConfirmDelete.Content = $"永久删除 {prepared.Targets.Count} 条";
            }
            DeleteList.ScrollIntoView(DeleteList.Items[0]);
            if (!quick) AcceptDelete.Visibility = Visibility.Visible;
            ConfirmDelete.Visibility = DeleteWarning.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            DeleteHeading.Text = provider ? "无法检查提供商" : cleanup ? "无法核对清理范围" : "无法核对删除范围";
            DeleteSummary.Text = ex.Message + "\n未更改任何记录。";
        }
        finally { preparingDelete = false; }
    }

    private void CloseDeleteReview()
    {
        DeleteOverlay.Visibility = Visibility.Collapsed;
        RestoreAfterReview();
        DeleteList.ItemsSource = null;
        deleteReview = null;
        cleanupReview = null;
        AcceptDelete.IsChecked = false;
        Workspace.IsEnabled = true;
        (OnHome ? QuickProvider : providerReview != null ? CheckProvider : inIndexOnly ? CleanupButton : DeleteButton).Focus();
        providerReview = null;
    }

    private void CancelDeleteClick(object sender, RoutedEventArgs args) => CloseDeleteReview();

    private async void ConfirmDeleteClick(object sender, RoutedEventArgs args)
    {
        if (!DeleteOverlay.IsVisible || !ConfirmDelete.IsVisible) return;
        if (OnHome ? providerReview == null : AcceptDelete.IsChecked != true) return;
        var clean = cleanupReview;
        var confirmed = deleteReview;
        var migration = providerReview;
        CloseDeleteReview();
        if (migration != null) await RunBatch("切换提供商", migration.Targets, migration.Run, checkRestart: true);
        else if (clean != null && inIndexOnly) await RunBatch("清理索引", clean.Targets,
            (progress, stop) => Task.FromResult(clean.Run(progress, stop)));
        else if (confirmed != null) await Perform(HistoryAction.Delete, "永久删除", confirmed);
    }

    private void StopOperation(object sender, RoutedEventArgs args)
    {
        operationStop?.Cancel();
        StopBatch.IsEnabled = false;
        OperationStatus.Text = "正在完成当前记录，随后停止…";
    }

    private void WaitForOperationOnClose(object? sender, CancelEventArgs args)
    {
        if (operationStop == null) return;
        args.Cancel = true;
        closeAfterOperation = true;
        StopOperation(this, new RoutedEventArgs());
    }

    private void DismissResult(object sender, RoutedEventArgs args) => OperationNotice.Visibility = Visibility.Collapsed;

    private Task Perform(HistoryAction action, string label, DeleteReview? review = null)
    {
        if (action == HistoryAction.Delete && (review == null || Archived.IsChecked != true)) return Task.CompletedTask;
        var targets = review?.Targets ?? Targets().Where(c => HistoryOperations.AppliesTo(c, action)).ToList();
        return RunBatch(label, targets, (progress, stop) =>
            HistoryOperations.RunAsync(root, targets, action, progress, stop, review), review != null, action == HistoryAction.Index);
    }

    private async Task RunBatch(string label, IReadOnlyList<Chat> targets,
        Func<IProgress<int>, CancellationToken, Task<OperationResult>> run, bool reportCache = false, bool checkRestart = false)
    {
        if (targets.Count == 0 || !indexAvailable || operationStop != null || refreshing || preparingDelete || DeleteOverlay.IsVisible) return;
        using var stop = new CancellationTokenSource();
        operationStop = stop;
        UpdateHome();
        SidebarPanel.IsEnabled = Actions.IsEnabled = BatchPanel.IsEnabled = OpenInCodex.IsEnabled = MarkPreview.IsEnabled = MarkIndex.IsEnabled = false;
        StopBatch.IsEnabled = true;
        OperationNotice.Visibility = StopBatch.Visibility = OperationProgress.Visibility = Visibility.Visible;
        DismissNotice.Visibility = OperationErrors.Visibility = Visibility.Collapsed;
        OperationErrors.Clear();
        OperationProgress.Maximum = targets.Count;
        OperationProgress.Value = 0;
        OperationStatus.Text = $"正在{label}  0 / {targets.Count}";
        var progress = new Progress<int>(done =>
        {
            if (operationStop != stop || stop.IsCancellationRequested) return;
            OperationProgress.Value = done;
            OperationStatus.Text = done == targets.Count ? "正在核对本地索引和文件…" : $"正在{label}  {done} / {targets.Count}";
        });
        string? restartSummary = null;
        try
        {
            var result = await Task.Run(() => run(progress, stop.Token));
            if (checkRestart && result.Succeeded > 0) await CheckDesktop(repaired: true);
            var parts = new List<string> { $"{label}成功 {result.Succeeded} 条" };
            if (result.Errors.Count > 0) parts.Add($"失败 {result.Errors.Count} 条");
            if (result.Skipped > 0) parts.Add($"未处理 {result.Skipped} 条");
            var completed = targets.Take(targets.Count - result.Skipped)
                .Where(item => !result.Errors.ContainsKey(item.Id)).Select(item => item.Id).ToHashSet();
            if (reportCache && result.Succeeded > 0)
            {
                int cached = result.Inventory.Chats.Count(c => c.Section == ChatSection.IndexOnly && completed.Contains(c.Id));
                if (cached > 0) parts.Add($"{cached} 条仍有旧索引或缓存，见「仅索引」");
            }
            OperationStatus.Text = string.Join("  ·  ", parts);
            if (checkRestart && result.Succeeded > 0 && restartNeeded)
                restartSummary = OperationStatus.Text;
            if (OnHome && restartNeeded && checkRestart && result.Succeeded > 0)
                OperationStatus.Text += desktopState == DesktopState.RestartRequired ? "  ·  请重启桌面版" : "  ·  请确认桌面版已重启";
            if (result.Errors.Count > 0)
            {
                var names = targets.ToDictionary(c => c.Id, c => c.Title);
                OperationErrors.Text = string.Join("\n", result.Errors.Select(e => $"{names[e.Key]}  —  {e.Value}"));
                OperationErrors.Visibility = Visibility.Visible;
            }
            if (Multi && !OnHome)
            {
                foreach (var row in Rows)
                    if (completed.Contains(row.Chat.Id)) row.IsMarked = false;
            }
            ShowInventory(result.Inventory);
        }
        catch (Exception ex)
        {
            OperationStatus.Text = $"未能核实{label}结果，请按 F5 刷新后重试。";
            OperationErrors.Text = ex.Message;
            OperationErrors.Visibility = Visibility.Visible;
            indexAvailable = false;
        }
        finally
        {
            operationStop = null;
            UpdateHome();
            SidebarPanel.IsEnabled = BatchPanel.IsEnabled = OpenInCodex.IsEnabled = MarkPreview.IsEnabled = MarkIndex.IsEnabled = true;
            StopBatch.Visibility = OperationProgress.Visibility = Visibility.Collapsed;
            DismissNotice.Visibility = Visibility.Visible;
            UpdateSelection();
            if (closeAfterOperation) Close();
        }
        if (restartSummary == null || !IsLoaded || closeAfterOperation || !restartNeeded) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        restartDialog = new RestartDialog(this, restartSummary, desktopState);
        try { restartDialog.ShowDialog(); }
        finally { restartDialog = null; }
    }
}
