using System.Windows;
using GitCraft.Models;
using GitCraft.Views;
using Microsoft.Win32;

namespace GitCraft.Services;

/// <summary>WPF implementation of <see cref="IDialogService"/>. Owner is the main window.</summary>
public sealed class DialogService : IDialogService
{
    private static Window? Owner => Application.Current?.MainWindow;

    public string? PickFolder(string title = "Open Git repository", string? initialDirectory = null)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && System.IO.Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        var owner = Owner;
        var result = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == true ? dialog.FolderName : null;
    }

    public Task<NewBranchRequest?> ShowNewBranchDialogAsync(
        string suggestedName,
        IReadOnlyList<string> startPoints,
        string defaultStartPoint)
    {
        var dialog = new NewBranchDialog(suggestedName, startPoints, defaultStartPoint);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<CloneRequest?> ShowCloneDialogAsync(string? suggestedRoot = null)
    {
        var dialog = new CloneDialog(suggestedRoot);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<RepositoryBrowserResult?> ShowRepositoryBrowserDialogAsync(
        string rootPath,
        IReadOnlyList<string> openRepositoryPaths)
    {
        var dialog = new RepositoryBrowserDialog(rootPath, openRepositoryPaths);
        AttachOwner(dialog);
        dialog.ShowDialog();
        // Return the result even when cancelled: changing the root folder inside the browser
        // is an explicit choice the caller should persist either way.
        return Task.FromResult(dialog.Result);
    }

    public Task<TagRequest?> ShowTagDialogAsync(
        string suggestedName,
        string targetDisplay,
        bool annotatedDefault)
    {
        var dialog = new TagDialog(suggestedName, targetDisplay, annotatedDefault);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<MergeRequest?> ShowMergeDialogAsync(
        string sourceName,
        string targetName,
        bool sourceIsRemote)
    {
        var dialog = new MergeDialog(sourceName, targetName, sourceIsRemote);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<string?> ShowSetUpstreamDialogAsync(
        string branchName,
        string? currentUpstream,
        IReadOnlyList<string> candidates)
    {
        var dialog = new SetUpstreamDialog(branchName, currentUpstream, candidates);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Upstream : null);
    }

    public Task<ReflogRequest?> ShowReflogDialogAsync(
        IReadOnlyList<ReflogEntry> entries,
        string targetDisplay)
    {
        var dialog = new ReflogDialog(entries, targetDisplay);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<ConflictDialogResult?> ShowConflictDialogAsync(
        ConflictVersions versions,
        string? progressText = null)
    {
        var dialog = new ConflictDialog(versions, progressText);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Result : null);
    }

    public async Task ShowFileHistoryDialogAsync(
        string path,
        IReadOnlyList<FileHistoryEntry> entries,
        Func<FileHistoryEntry, CancellationToken, Task<DiffDocument>> loadDiffAsync,
        Func<CancellationToken, Task<BlameDocument>> loadBlameAsync,
        Func<bool, CancellationToken, Task<IReadOnlyList<FileHistoryEntry>>> reloadHistoryAsync,
        Func<FileHistoryEntry, CancellationToken, Task<string?>> openAtCommitAsync,
        bool startInBlameMode = false,
        Func<Task>? filterByFileAsync = null)
    {
        var dialog = new FileHistoryDialog(
            path,
            entries,
            loadDiffAsync,
            loadBlameAsync,
            reloadHistoryAsync,
            openAtCommitAsync,
            startInBlameMode,
            filterByFileAsync is not null);
        AttachOwner(dialog);
        dialog.ShowDialog();

        // The dialog is closed by now, so the callback can safely drive the (non-modal)
        // History list behind it.
        if (dialog.FilterByFileRequested && filterByFileAsync is not null)
        {
            await filterByFileAsync();
        }
    }

    public Task<StashDetailRequest?> ShowStashDetailDialogAsync(
        StashEntry stash,
        Func<StashEntry, CancellationToken, Task<DiffDocument>> loadDiffAsync)
    {
        var dialog = new StashDetailDialog(stash, loadDiffAsync);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<RemoteRequest?> ShowRemotesDialogAsync(
        IReadOnlyList<RemoteInfo> remotes,
        string targetDisplay,
        bool canPush)
    {
        var dialog = new RemotesDialog(remotes, targetDisplay, canPush);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<WorktreeActionRequest?> ShowWorktreesDialogAsync(
        IReadOnlyList<WorktreeInfo> worktrees,
        string repoRoot,
        IReadOnlyList<string> localBranchNames,
        IReadOnlyList<string> startPoints,
        string defaultStartPoint)
    {
        var dialog = new WorktreesDialog(worktrees, repoRoot, localBranchNames, startPoints, defaultStartPoint);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<SubmoduleActionRequest?> ShowSubmodulesDialogAsync(
        IReadOnlyList<SubmoduleInfo> submodules,
        string repoRoot)
    {
        var dialog = new SubmodulesDialog(submodules, repoRoot);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Request : null);
    }

    public Task<IReadOnlyList<RebaseTodoEntry>?> ShowRebaseDialogAsync(RebasePlan plan)
    {
        var dialog = new RebaseDialog(plan);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Entries : null);
    }

    public Task ShowOperationLogDialogAsync(OperationLog log)
    {
        var dialog = new OperationLogDialog(log);
        AttachOwner(dialog);
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText, bool destructive = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmText, destructive);
        AttachOwner(dialog);
        return Task.FromResult(dialog.ShowDialog() == true);
    }

    public Task ShowMessageAsync(string title, string message, bool isError = false)
    {
        var dialog = new MessageDialog(title, message, isError);
        AttachOwner(dialog);
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    public Task<string?> PromptAsync(string title, string label, string initialValue = "")
    {
        var dialog = new PromptDialog(title, label, initialValue);
        AttachOwner(dialog);
        var result = dialog.ShowDialog();
        return Task.FromResult(result == true ? dialog.Value : null);
    }

    private static void AttachOwner(Window dialog)
    {
        var owner = Owner;
        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }
    }
}
