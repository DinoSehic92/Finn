using Avalonia;
using Avalonia.Controls;
using System;
using Avalonia.Interactivity;
using System.Linq;
using Finn.ViewModels;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Input;
using System.Collections.Generic;
using Finn.Model;
using System.IO;
using Avalonia.Platform.Storage;
using System.Threading.Tasks;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Finn.Views;

public partial class MainView
{
#region Shared Projects

    private TreeNodeData? _lastRightClickedNode;
    private GroupData? _contextMenuGroup;
    /// <summary>
    /// The project resolved from the right-clicked node, used only for context-menu display.
    /// Never assigned to CurrentProject; keeps right-click purely read-only.
    /// </summary>
    private ProjectData? _contextMenuProject;

    /// <summary>
    /// Fires when the user right-clicks a tree node's StackPanel, before the context menu opens.
    /// Captures the node and resolves the associated project (if any) for menu rendering.
    /// Does NOT change CurrentProject — navigation is a separate, deliberate user action.
    /// </summary>
    private void OnTreeNodeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // Clear state from any previous right-click before capturing the new one.
        _lastRightClickedNode = null;
        _contextMenuProject = null;
        _contextMenuGroup = null;

        if (sender is Control control && control.DataContext is TreeNodeData node)
        {
            _lastRightClickedNode = node;
            _contextMenuProject = node.Tag == "All Types"
                ? _ctx.Storage.StoredProjects.FirstOrDefault(p => p.Namn == node.Header)
                : null;
            _contextMenuGroup = node.Tag is "Group" or "Subgroup"
                ? _ctx.Storage.ProjectGroups.FirstOrDefault(g => g.Id == node.GroupId)
                : null;
            _contextMenuGroup = ResolveSharedGroupRoot(_contextMenuGroup);
        }
    }

    private void OnTreeNewProjectButton(object? sender, RoutedEventArgs e)
    {
        _ctx.OpenProjectNewDia(ParentWindow);
    }

    private void OnTreeContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is not ContextMenu menu) return;

        // If OnTreeNodeContextRequested wasn't called (right-click landed on indentation/empty space),
        // fall back to the tree's selected item so the menu still reflects the highlighted node.
        if (_lastRightClickedNode == null)
        {
            _lastRightClickedNode = MainTree.SelectedItem as TreeNodeData;
            _contextMenuProject = _lastRightClickedNode?.Tag == "All Types"
                ? _ctx.Storage.StoredProjects.FirstOrDefault(p => p.Namn == _lastRightClickedNode.Header)
                : null;
            _contextMenuGroup = _lastRightClickedNode?.Tag is "Group" or "Subgroup"
                ? _ctx.Storage.ProjectGroups.FirstOrDefault(g => g.Id == _lastRightClickedNode.GroupId)
                : null;
            _contextMenuGroup = ResolveSharedGroupRoot(_contextMenuGroup);
        }

        string tag = _lastRightClickedNode?.Tag ?? string.Empty;
        bool isProjectNode  = tag == "All Types";
        bool isGroupNode    = tag == "Group";
        bool isSubgroupNode = tag == "Subgroup";
        bool isAnyGroup     = isGroupNode || isSubgroupNode;
        // Read share state from the right-clicked project, NOT CurrentProject.
        bool isShared       = _contextMenuProject?.IsShared == true;
        bool isViewer       = _contextMenuProject?.IsViewer == true;
        bool isSuperuser    = _ctx.UI.SuperuserMode;

        bool showProjectActions = isProjectNode;
        bool showShareActions   = isSuperuser && (isProjectNode || isAnyGroup);

        foreach (var child in menu.Items)
        {
            switch (child)
            {
                case Separator sep:
                    sep.IsVisible = sep.Name switch
                    {
                        "GroupSeparator"  => isAnyGroup,
                        "SharedSeparator" => showShareActions,
                        "RemoveSeparator" => showProjectActions,
                        _                 => true
                    };
                    break;
                case MenuItem mi:
                    mi.IsVisible = mi.Name switch
                    {
                        "NewProjectMenuItem"         => true,
                        "NewGroupMenuItem"           => !isAnyGroup,
                        "RenameGroupMenuItem"        => isAnyGroup,
                        "RemoveGroupMenuItem"        => isAnyGroup,
                        "EditProjectMenuItem"        => showProjectActions,
                        "ExportProjectMenuItem"      => showProjectActions,
                        "TreeColorMenuItem"          => showProjectActions || isAnyGroup,
                        "ShareMenuItem"              => showShareActions || isSuperuser && !isProjectNode && !isAnyGroup,
                        "RemoveProjectMenuItem"      => showProjectActions,
                        _                            => true
                    };

                    if (mi.Name == "ShareMenuItem")
                    {
                        foreach (var shareChild in mi.Items)
                        {
                            if (shareChild is Separator shareSeparator && shareSeparator.Name == "GroupSyncSeparator")
                            {
                                shareSeparator.IsVisible = isAnyGroup;
                            }
                            else if (shareChild is MenuItem shareItem)
                            {
                                shareItem.IsVisible = shareItem.Name switch
                                {
                                    "ImportSharedMenuItem" => isSuperuser,
                                    "ImportSharedGroupMenuItem" => isSuperuser,
                                    "MakeSharedMenuItem" => showShareActions && isProjectNode && !isShared,
                                    "PushMenuItem" => showShareActions && isProjectNode && isShared && !isViewer,
                                    "PullMenuItem" => showShareActions && isProjectNode && isShared,
                                    "ShareSettingsMenuItem" => showShareActions && isProjectNode && isShared && (_contextMenuProject?.IsOriginalOwner == true),
                                    "UnshareMenuItem" => showShareActions && isProjectNode && isShared,
                                    "RestoreBackupMenuItem" => showShareActions && isProjectNode && isShared,
                                    "MakeGroupSharedMenuItem" => showShareActions && isAnyGroup && _contextMenuGroup?.IsShared != true,
                                    "PushGroupMenuItem" => showShareActions && isAnyGroup && _contextMenuGroup?.IsShared == true && _ctx.CanPushSharedGroup(_contextMenuGroup),
                                    "PullGroupMenuItem" => showShareActions && isAnyGroup && _contextMenuGroup?.IsShared == true,
                                    "UnshareGroupMenuItem" => showShareActions && isAnyGroup && _contextMenuGroup?.IsShared == true,
                                    _ => true
                                };
                            }
                        }
                    }
                    break;
            }
        }
    }

    private async void OnMakeProjectShared(object? sender, RoutedEventArgs e)
    {
        var project = _contextMenuProject;
        if (ParentWindow is not TopLevel topLevel || project == null) return;

        var window = topLevel as MainWindow;
        if (window == null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = "Select shared server folder",
                AllowMultiple = false
            });

        if (folders.Count == 0) return;

        string serverFolder = folders[0].Path.LocalPath;

        _ctx.MakeProjectShared(project, serverFolder);

        // Let the owner choose the sharing mode before the first push
        var settingsDia = new Finn.Dialogs.xShareSettingsDia();
        _ctx.ConfigureWindow(settingsDia, window);
        settingsDia.SetCurrentMode(project.OneWayShare);
        await settingsDia.ShowDialog(window);

        if (!settingsDia.Confirmed)
        {
            // User cancelled — undo the shared link
            _ctx.UnshareProject(project);
            return;
        }

        _ctx.SetSharingMode(project, settingsDia.OneWayShare);

        // Now show the push confirmation
        var pushDia = new Finn.Dialogs.xSharedPushDia();
        _ctx.ConfigureWindow(pushDia, window);
        string expectedRevision;
        try
        {
            expectedRevision = MainViewModel.GetSharedFileRevision(project.SharedPath!);
        }
        catch (Exception ex)
        {
            _ctx.LogAndNotify(ex, "Read shared project revision");
            _ctx.UnshareProject(project);
            return;
        }
        string? conflict = _ctx.CheckPushConflict(project);
        if (conflict != null)
            pushDia.SetWarning(conflict);
        await pushDia.ShowDialog(window);

        if (pushDia.Confirmed)
        {
            _ctx.PushProjectFiltered(project, expectedRevision);
            _ctx.BuildTreeData();
        }
        else
        {
            // User cancelled push — undo the shared link
            _ctx.UnshareProject(project);
        }
    }

    private async void OnImportSharedProject(object? sender, RoutedEventArgs e)
    {
        var topLevel = (TopLevel)ParentWindow;
        if (topLevel == null) return;

        var jsonType = new FilePickerFileType("Shared Project") { Patterns = ["*.json"] };
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Import shared project",
                AllowMultiple = false,
                FileTypeFilter = [jsonType]
            });

        if (files.Count == 0) return;

        if (_ctx.ImportSharedProject(files[0].Path.LocalPath))
            _ctx.RefreshFolderWatchers();
    }

    private async void OnPushProject(object? sender, RoutedEventArgs e)
    {
        var project = _contextMenuProject;
        if (project?.SharedPath == null || project.IsViewer) return;

        var window = ParentWindow;
        if (window == null) return;

        var dialog = new Finn.Dialogs.xSharedPushDia();
        _ctx.ConfigureWindow(dialog, window);
        string expectedRevision;
        try
        {
            expectedRevision = MainViewModel.GetSharedFileRevision(project.SharedPath);
        }
        catch (Exception ex)
        {
            _ctx.LogAndNotify(ex, "Read shared project revision");
            return;
        }

        // Check for server-side changes since last sync
        string? conflict = _ctx.CheckPushConflict(project);
        if (conflict != null)
            dialog.SetWarning(conflict);
        else if (project.SharedSyncStatus == SharedSyncState.InSync)
            dialog.SetWarning("Server is already up to date with your local copy.");

        await dialog.ShowDialog(window);

        if (dialog.Confirmed)
            _ctx.PushProjectFiltered(project, expectedRevision);
    }

    private async void OnShareSettings(object? sender, RoutedEventArgs e)
    {
        var project = _contextMenuProject;
        if (project == null || !project.IsOriginalOwner) return;

        var window = ParentWindow;
        if (window == null) return;

        var dialog = new Finn.Dialogs.xShareSettingsDia();
        _ctx.ConfigureWindow(dialog, window);
        dialog.SetCurrentMode(project.OneWayShare);
        await dialog.ShowDialog(window);

        if (!dialog.Confirmed) return;

        _ctx.SetSharingMode(project, dialog.OneWayShare);

        string modeLabel = dialog.OneWayShare ? "one-way" : "collaborative";
        _ctx.PreviewVM.StatusMessage = $"Sharing mode set to {modeLabel}. Push to apply for other users.";
    }

    private async void OnPullProject(object? sender, RoutedEventArgs e)
    {
        var project = _contextMenuProject;
        if (project?.SharedPath == null) return;

        var window = ParentWindow;
        if (window == null) return;

        // Read the server copy for diffing
        var (serverProject, serverRevision) = MainViewModel.ReadServerProjectSnapshot(project.SharedPath);
        if (serverProject == null || serverRevision == null)
        {
            string msg = File.Exists(project.SharedPath)
                ? "Pull failed: could not parse server file"
                : $"Pull failed: server file not found at {project.SharedPath}";
            _ctx.PreviewVM.StatusMessage = msg;
            return;
        }

        // Build and show diff
        var entries = _ctx.BuildPullDiff(project, serverProject);
        string summary = MainViewModel.BuildPullSummary(entries);

        var dialog = new Finn.Dialogs.xSharedPullDia();
        dialog.DataContext = _ctx;
        dialog.FontFamily = window.FontFamily;
        dialog.RequestedThemeVariant = window.ActualThemeVariant;
        dialog.SetDiff(entries, summary);

        if (project.IsViewer)
            dialog.SetViewerMode();

        await dialog.ShowDialog(window);

        if (dialog.Confirmed)
            _ctx.MergeProject(project, serverProject, dialog.KeepLocalEntries, serverRevision);
    }

    private async void OnUnshareProject(object? sender, RoutedEventArgs e)
    {
        var project = _contextMenuProject;
        if (project == null || ParentWindow == null) return;

        var dialog = new Finn.Dialogs.xMessageDia();
        _ctx.ConfigureWindow(dialog, ParentWindow);
        dialog.SetMessage("This will make the project local-only. You can re-import the shared copy later.");
        await dialog.ShowDialog(ParentWindow);

        if (dialog.Confirmed)
            _ctx.UnshareProject(project);
    }

    private async void OnRestoreBackup(object? sender, RoutedEventArgs e)
    {
        if (_ctx.CurrentProject == null) return;

        var window = ParentWindow;
        if (window == null) return;

        var dialog = new Finn.Dialogs.xBackupBrowserDia();
        _ctx.ConfigureWindow(dialog, window);
        dialog.SetBackups(_ctx.GetBackupDirectory(), _ctx.CurrentProject.Namn);

        await dialog.ShowDialog(window);

        if (dialog.Confirmed && !string.IsNullOrEmpty(dialog.SelectedBackupPath))
            _ctx.RestoreFromBackup(dialog.SelectedBackupPath);
    }

    private GroupData? ResolveSharedGroupRoot(GroupData? group)
    {
        if (group == null || group.IsShared || string.IsNullOrEmpty(group.ParentGroup))
            return group;

        var parent = _ctx.Storage.ProjectGroups.FirstOrDefault(candidate =>
            candidate.Name == group.ParentGroup && candidate.Category == group.Category);
        return parent?.IsShared == true ? parent : group;
    }

    private async void OnMakeGroupShared(object? sender, RoutedEventArgs e)
    {
        var group = _contextMenuGroup;
        if (group == null || ParentWindow is not TopLevel topLevel) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select shared group folder",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;

        if (!_ctx.MakeGroupShared(group, folders[0].Path.LocalPath)) return;

        var settingsDia = new Finn.Dialogs.xShareSettingsDia();
        _ctx.ConfigureWindow(settingsDia, ParentWindow);
        bool currentMode = _ctx.Storage.StoredProjects
            .FirstOrDefault(project => project.SharedGroupId == group.Id)?.OneWayShare ?? true;
        settingsDia.SetCurrentMode(currentMode);
        await settingsDia.ShowDialog(ParentWindow);
        if (!settingsDia.Confirmed)
        {
            _ctx.UnshareGroup(group);
            return;
        }
        _ctx.SetGroupSharingMode(group, settingsDia.OneWayShare);

        var dialog = new Finn.Dialogs.xSharedGroupSyncDia();
        _ctx.ConfigureWindow(dialog, ParentWindow);
        dialog.SetItems($"Share '{group.Name}'", "Share & Push", _ctx.GetGroupPushItems(group));
        await dialog.ShowDialog(ParentWindow);

        if (dialog.Confirmed)
            _ctx.PushSharedGroup(group, dialog.SelectedItems);
        else
            _ctx.UnshareGroup(group);
    }

    private async void OnUnshareGroup(object? sender, RoutedEventArgs e)
    {
        var group = _contextMenuGroup;
        if (group == null || ParentWindow == null) return;

        var dialog = new Finn.Dialogs.xMessageDia();
        _ctx.ConfigureWindow(dialog, ParentWindow);
        dialog.SetMessage("This will unlink the group and its projects on this computer. The shared server files will not be deleted.");
        await dialog.ShowDialog(ParentWindow);
        if (dialog.Confirmed)
            _ctx.UnshareGroup(group);
    }

    private async void OnImportSharedGroup(object? sender, RoutedEventArgs e)
    {
        if (ParentWindow is not TopLevel topLevel) return;

        var indexType = new FilePickerFileType("Finn Shared Group") { Patterns = ["*.finn-group.json"] };
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import shared group",
            AllowMultiple = false,
            FileTypeFilter = [indexType]
        });
        if (files.Count > 0)
            _ctx.ImportSharedGroup(files[0].Path.LocalPath);
    }

    private async void OnPushGroup(object? sender, RoutedEventArgs e)
    {
        var group = _contextMenuGroup;
        if (group == null || ParentWindow == null) return;

        var dialog = new Finn.Dialogs.xSharedGroupSyncDia();
        _ctx.ConfigureWindow(dialog, ParentWindow);
        dialog.SetItems($"Push '{group.Name}'", "Push Selected", _ctx.GetGroupPushItems(group));
        await dialog.ShowDialog(ParentWindow);
        if (dialog.Confirmed)
            _ctx.PushSharedGroup(group, dialog.SelectedItems);
    }

    private async void OnPullGroup(object? sender, RoutedEventArgs e)
    {
        var group = _contextMenuGroup;
        if (group == null || ParentWindow == null) return;

        string expectedManifestRevision;
        try
        {
            expectedManifestRevision = MainViewModel.GetSharedFileRevision(group.SharedPath!);
        }
        catch (Exception ex)
        {
            _ctx.LogAndNotify(ex, "Read shared group index revision");
            return;
        }
        var items = _ctx.GetGroupPullItems(group);
        if (string.IsNullOrWhiteSpace(group.SharedPath) || !File.Exists(group.SharedPath))
            return;

        var dialog = new Finn.Dialogs.xSharedGroupSyncDia();
        _ctx.ConfigureWindow(dialog, ParentWindow);
        dialog.SetItems($"Pull '{group.Name}'", "Pull Selected", items);
        await dialog.ShowDialog(ParentWindow);
        if (dialog.Confirmed)
            _ctx.PullSharedGroup(group, dialog.SelectedItems, expectedManifestRevision);
    }

    #endregion

    private void OnTreeEditColor(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string colorName }) return;

        string nodeTag = _lastRightClickedNode?.Tag ?? string.Empty;

        if (nodeTag == "All Types" && _contextMenuProject != null)
        {
            _contextMenuProject.ColorTag = colorName;
            _ctx.MarkDirty();
            _ctx.UpdateTreeview();
        }
        else if (nodeTag is "Group" or "Subgroup")
        {
            string? groupName = _lastRightClickedNode?.GroupName;
            var group = _ctx.Storage.ProjectGroups.FirstOrDefault(g => g.Name == groupName);
            if (group != null)
            {
                group.ColorTag = colorName;
                _ctx.MarkDirty();
                _ctx.UpdateTreeview();
            }
        }
    }
}
