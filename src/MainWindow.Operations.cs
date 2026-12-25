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
        : Selected is { File: not null } chat ? [chat] : [];
    private CancellationTokenSource? operationStop;
    private DeleteReview? deleteReview;
    private bool preparingDelete;
    private bool closeAfterOperation;
    private bool indexAvailable;

    private void ToggleMulti(object sender, RoutedEventArgs args)
    {
        if (operationStop != null || IndexOnly.IsChecked == true) return;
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
        SelectionTools.Visibility = MarkPreview.Visibility = Multi ? Visibility.Visible : Visibility.Collapsed;
        OpenInCodex.Visibility = Multi ? Visibility.Collapsed : Visibility.Visible;
        BatchPanel.Visibility = Multi && (Selected == null || showChosen) ? Visibility.Visible : Visibility.Collapsed;
        BackToChat.Visibility = showChosen ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = Selected?.File != null && !showChosen ? Visibility.Visible : Visibility.Collapsed;
        IndexPanel.Visibility = Selected is { File: null } ? Visibility.Visible : Visibility.Collapsed;
        Welcome.Visibility = !Multi && Selected == null ? Visibility.Visible : Visibility.Collapsed;
        MultiButton.Content = Multi ? "完成" : "多选";
        MultiButton.Visibility = IndexOnly.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        MultiButton.IsEnabled = Multi || ChatList.Items.Count > 0;
        ClearChoices.IsEnabled = count > 0;
        ChooseAll.Content = $"全选 {ChatList.Items.Count} 条";
        ChooseAll.IsEnabled = count < ChatList.Items.Count;
        ChoiceCount.Text = $"已选 {count} 条";
        ViewChoices.IsEnabled = count > 0 && Selected != null;
        ViewChoices.ToolTip = showChosen ? "返回会话" : "查看已选清单";
        ChosenChats.ItemsSource = Multi ? chosen : null;
        BatchHeading.Text = count == 0 ? "先看内容，再勾选会话" : $"已选 {count} 条会话";
        BatchDescription.Text = count == 0 ? "点左侧标题阅读对话，勾选复选框加入批量操作。" :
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
        string previewStatus = Multi && !showChosen && PreviewRow is { } row
            ? row.IsMarked ? "当前会话已勾选。" : "当前会话未勾选。"
            : "";
        OperationHint.Text = !indexAvailable ? "请按 F5 重新读取索引。" :
            previewStatus + (DeleteButton.Visibility == Visibility.Visible
                ? "永久删除会影响关联子任务，无法撤销。" : "关联子任务可能一同归档或恢复。");
    }

    private async void RepairClick(object sender, RoutedEventArgs args) => await Perform(HistoryAction.Index, "恢复索引");
    private async void ArchiveClick(object sender, RoutedEventArgs args) => await Perform(HistoryAction.Archive, "归档");
    private async void UnarchiveClick(object sender, RoutedEventArgs args) => await Perform(HistoryAction.Unarchive, "取消归档");

    private async void DeleteClick(object sender, RoutedEventArgs args)
    {
        if (Archived.IsChecked != true || !indexAvailable || refreshing || operationStop != null ||
            preparingDelete || deleteReview != null) return;
        var selection = Targets();
        if (selection.Count == 0) return;
        preparingDelete = true;
        Workspace.IsEnabled = false;
        AcceptDelete.IsChecked = false;
        AcceptDelete.Visibility = ConfirmDelete.Visibility = DeleteWarning.Visibility = Visibility.Collapsed;
        DeleteHeading.Text = "正在核对归档会话…";
        DeleteSummary.Text = "检查主索引、归档文件和关联子任务";
        DeleteOverlay.Visibility = Visibility.Visible;
        CancelDelete.Focus();
        try
        {
            var prepared = await Task.Run(() => DeleteReview.Prepare(root, selection));
            if (!IsLoaded || !DeleteOverlay.IsVisible) return;
            deleteReview = prepared;
            DeleteList.ItemsSource = prepared.Entries;
            DeleteList.ScrollIntoView(prepared.Entries[0]);
            DeleteHeading.Text = $"永久删除 {prepared.Targets.Count} 条归档会话？";
            DeleteSummary.Text = $"已选 {prepared.Targets.Count} 条会话  ·  检测到 {prepared.ChildCount} 条关联子任务";
            ConfirmDelete.Content = $"永久删除 {prepared.Targets.Count} 条";
            AcceptDelete.Visibility = ConfirmDelete.Visibility = DeleteWarning.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            DeleteHeading.Text = "无法核对删除范围";
            DeleteSummary.Text = ex.Message + "\n没有删除任何会话。";
        }
        finally { preparingDelete = false; }
    }

    private void CloseDeleteReview()
    {
        DeleteOverlay.Visibility = Visibility.Collapsed;
        DeleteList.ItemsSource = null;
        deleteReview = null;
        AcceptDelete.IsChecked = false;
        Workspace.IsEnabled = true;
        DeleteButton.Focus();
    }

    private void CancelDeleteClick(object sender, RoutedEventArgs args) => CloseDeleteReview();

    private async void ConfirmDeleteClick(object sender, RoutedEventArgs args)
    {
        if (deleteReview is not { } confirmed || !DeleteOverlay.IsVisible || AcceptDelete.IsChecked != true) return;
        CloseDeleteReview();
        await Perform(HistoryAction.Delete, "永久删除", confirmed);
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

    private async Task Perform(HistoryAction action, string label, DeleteReview? review = null)
    {
        if (!indexAvailable || operationStop != null || refreshing || preparingDelete || deleteReview != null) return;
        if (action == HistoryAction.Delete && (review == null || Archived.IsChecked != true)) return;
        var targets = review?.Targets ?? Targets().Where(c => HistoryOperations.AppliesTo(c, action)).ToList();
        if (targets.Count == 0) return;
        using var stop = new CancellationTokenSource();
        operationStop = stop;
        SidebarPanel.IsEnabled = Actions.IsEnabled = BatchPanel.IsEnabled = OpenInCodex.IsEnabled = MarkPreview.IsEnabled = false;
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
        try
        {
            var result = await Task.Run(() => HistoryOperations.RunAsync(root, targets, action, progress, stop.Token, review));
            var parts = new List<string> { $"{label}成功 {result.Succeeded} 条" };
            if (result.Errors.Count > 0) parts.Add($"失败 {result.Errors.Count} 条");
            if (result.Skipped > 0) parts.Add($"未处理 {result.Skipped} 条");
            var completed = targets.Take(targets.Count - result.Skipped)
                .Where(item => !result.Errors.ContainsKey(item.Id)).Select(item => item.Id).ToHashSet();
            if (review != null && result.Succeeded > 0)
            {
                int cached = result.Inventory.Chats.Count(c => c.Section == ChatSection.IndexOnly && completed.Contains(c.Id));
                if (cached > 0) parts.Add($"{cached} 条仍有旧索引或缓存，见「仅索引」");
            }
            OperationStatus.Text = string.Join("  ·  ", parts);
            if (result.Errors.Count > 0)
            {
                var names = targets.ToDictionary(c => c.Id, c => c.Title);
                OperationErrors.Text = string.Join("\n", result.Errors.Select(e => $"{names[e.Key]}  —  {e.Value}"));
                OperationErrors.Visibility = Visibility.Visible;
            }
            if (Multi)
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
            SidebarPanel.IsEnabled = BatchPanel.IsEnabled = OpenInCodex.IsEnabled = MarkPreview.IsEnabled = true;
            StopBatch.Visibility = OperationProgress.Visibility = Visibility.Collapsed;
            DismissNotice.Visibility = Visibility.Visible;
            UpdateSelection();
            if (closeAfterOperation) Close();
        }
    }
}
