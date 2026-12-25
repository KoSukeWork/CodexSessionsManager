# CodexSessionsManager

一个用于 Windows 的非官方 Codex 本地会话管理器。切换账号后，只要历史文件仍在同一个本地数据目录里，就能继续按项目或时间浏览、搜索和整理会话。

## 功能

- 按项目分组或最近更新时间排列，分开查看会话、归档、子任务和未索引记录。
- 读取本机的 `.jsonl` 和 `.jsonl.zst` 文件，支持在对话中查找、复制文字和打开原会话。
- 在多选模式下点标题预览内容，点复选框或「勾选这条」加入批量操作。点「已选 N 条」复查清单。调整搜索条件后，只保留仍匹配的勾选。
- 批量恢复索引、归档或取消归档，支持停止操作和查看失败原因。
- 提供浅色、深色和跟随系统三种外观。

## 构建与运行

需要 Windows x64 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。项目使用 C# 和 WPF，入口项目为 `src\CodexHistory.csproj`。

在仓库根目录打开 PowerShell，运行以下命令生成单文件程序。

```powershell
dotnet publish .\src\CodexHistory.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

双击 `publish\CodexHistory.exe` 启动。若只将 EXE 复制到另一台电脑，该电脑需要安装 .NET 10 桌面运行时（Windows Desktop Runtime x64）。重新打包前请退出正在运行的同名程序。

## 数据与隐私

默认从 `%USERPROFILE%\.codex` 读取本地历史。可用 `CODEX_HOME` 指定数据目录，用 `CODEX_SQLITE_HOME` 指定索引所在目录。请确保两者对应同一套数据。

浏览和查找在本机完成。管理器不提供云端同步，也不会切换登录账号。同一 Windows 用户下的多个账号可能共用历史目录，请留意个人和工作会话的访问范围。分享截图或错误信息前请检查标题、正文、路径和会话 ID。

恢复索引、归档和取消归档会调用本机的 Codex 服务并更新本地数据。归档状态的变更可能同时影响关联子任务。在 Codex 中打开原会话也可能更新索引。批量操作前建议备份历史目录，并先用少量会话核对结果。
