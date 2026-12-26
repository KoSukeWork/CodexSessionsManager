using System.Windows;

namespace CodexHistory;

public partial class RestartDialog : Window
{
    internal RestartDialog(MainWindow owner, string summary, DesktopState state)
    {
        Owner = owner;
        Resources = owner.Resources;
        InitializeComponent();
        Summary.Text = summary;
        if (state == DesktopState.Unknown)
        {
            Heading.Text = "请确认 Codex 桌面版已重启";
            Instructions.Text = "无法检测桌面版状态。如果修复前已打开 Codex，请保存工作，完全退出桌面版后重新打开。";
        }
    }

    private void Dismiss(object sender, RoutedEventArgs args) => DialogResult = true;
}
