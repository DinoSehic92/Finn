using Finn.Model;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Finn.ViewModels;

public partial class MainViewModel
{
    public bool PushProjectFiltered(ProjectData project, string? expectedServerRevision = null)
    {
        if (string.IsNullOrWhiteSpace(project.SharedPath))
            return false;
        if (project.IsViewer)
        {
            PreviewVM.StatusMessage = "Viewers cannot push to a one-way shared project.";
            return false;
        }

        try
        {
            string revision = expectedServerRevision ?? GetSharedFileRevision(project.SharedPath);
            string json = SerializeForPush(project);
            WriteAtomicIfRevision(project.SharedPath, json, revision);
            DateTime pushedWriteUtc = File.GetLastWriteTimeUtc(project.SharedPath);
            RegisterSuppressedSharedWrite(project.SharedPath, pushedWriteUtc);
            project.LastPushedUtc = pushedWriteUtc;
            project.LastSyncedRevision = ComputeSharedTextRevision(json);
            project.HasUnpublishedChanges = false;
            WriteSharedActivityLog(project, "pushed");
            MarkDirty(false);
            project.SharedSyncStatus = SharedSyncState.InSync;
            BuildTreeData();
            PreviewVM.StatusMessage = $"Pushed \"{project.Namn}\" to server";
            return true;
        }
        catch (SharedFileRevisionMismatchException)
        {
            project.SharedSyncStatus = SharedSyncState.Conflicted;
            PreviewVM.StatusMessage = $"Push cancelled for '{project.Namn}': the server changed during review. Pull the latest version and review again.";
            return false;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Push failed for '{project.Namn}': {ex.Message}";
            Utils.ErrorLogger.Log(ex, $"PushProjectFiltered({project.Namn})");
            return false;
        }
    }

    public bool MergeProject(ProjectData localProject, ProjectData server,
        HashSet<(string File, string Category)>? keepLocal = null, string? serverRevision = null)
    {
        var previousProject = currentProject;
        currentProject = localProject;
        try
        {
            if (serverRevision != null && localProject.SharedPath != null && GetSharedFileRevision(localProject.SharedPath) != serverRevision)
            {
                PreviewVM.StatusMessage = "Pull cancelled: the server project changed while the review was open. Reopen Pull to review the latest version.";
                return false;
            }

            return MergeProject(server, keepLocal, serverRevision);
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Pull failed: {ex.Message}";
            Utils.ErrorLogger.Log(ex, $"MergeProject({localProject.Namn}) revision check");
            return false;
        }
        finally
        {
            currentProject = previousProject;
            UpdateFilter();
            BuildTreeData();
        }
    }

    public bool MakeGroupShared(GroupData rootGroup, string sharedFolder)
    {
        if (rootGroup == null || string.IsNullOrWhiteSpace(sharedFolder))
            return false;

        var (groups, projects) = GetGroupContents(rootGroup);
        if (groups.Any(group => group.IsShared && group.Id != rootGroup.Id))
        {
            PreviewVM.StatusMessage = "A subgroup is already linked to a different shared group.";
            return false;
        }

        if (projects.Any(project => project.IsShared && project.SharedGroupId != rootGroup.Id))
        {
            PreviewVM.StatusMessage = "A project in this group is already shared separately. Unlink it before sharing the group.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(sharedFolder);
            foreach (var group in groups)
                EnsureGroupId(group);

            rootGroup.SharedPath ??= Path.Combine(sharedFolder,
                $"{SanitizeFileName(rootGroup.Name)}-{rootGroup.Id:N}.finn-group.json");
            rootGroup.LastSyncedRevision = null;
            rootGroup.IsOriginalOwner = true;

            foreach (var project in projects)
            {
                EnsureProjectId(project);
                project.SharedGroupId = rootGroup.Id;
                project.SharedPath = Path.Combine(sharedFolder, $"project-{project.ProjectId:N}.json");
                project.LastSyncedRevision = null;
                project.IsOriginalOwner = true;
                project.SharedRole = SharedRole.Owner;
                project.HasUnpublishedChanges = true;
                project.SharedSyncStatus = SharedSyncState.LocalAhead;
            }

            MarkDirty(false);
            RefreshFolderWatchers();
            BuildTreeData();
            PreviewVM.StatusMessage = $"Group '{rootGroup.Name}' is ready to share.";
            return true;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not prepare shared group: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(MakeGroupShared));
            return false;
        }
    }

    public void SetGroupSharingMode(GroupData rootGroup, bool oneWay)
    {
        if (!rootGroup.IsOriginalOwner)
            return;

        foreach (var project in Storage.StoredProjects.Where(project => project.SharedGroupId == rootGroup.Id))
        {
            if (project.OneWayShare == oneWay)
                continue;
            project.OneWayShare = oneWay;
            project.HasUnpublishedChanges = true;
            project.SharedSyncStatus = SharedSyncState.LocalAhead;
        }
        MarkDirty(false);
    }

    public List<SharedGroupSyncItem> GetGroupPushItems(GroupData rootGroup)
    {
        var (_, projects) = GetGroupContents(rootGroup);
        bool canManageMembers = rootGroup.IsOriginalOwner || projects.Any(project => project.SharedGroupId == rootGroup.Id && !project.IsViewer);

        return projects.Select(project =>
        {
            Guid projectId = project.ProjectId == Guid.Empty ? Guid.NewGuid() : project.ProjectId;
            bool linked = project.SharedGroupId == rootGroup.Id && project.IsShared;
            bool canAdd = !project.IsShared && canManageMembers && !string.IsNullOrWhiteSpace(rootGroup.SharedPath);
            bool canPush = (linked && !project.IsViewer) || canAdd;
            string filePath = linked
                ? project.SharedPath!
                : canAdd
                    ? Path.Combine(Path.GetDirectoryName(rootGroup.SharedPath!)!, $"project-{projectId:N}.json")
                    : string.Empty;
            string revision = "missing";
            if (canPush)
            {
                try
                {
                    revision = GetSharedFileRevision(filePath);
                }
                catch (Exception ex)
                {
                    canPush = false;
                    Utils.ErrorLogger.Log(ex, $"Read shared project revision: {filePath}");
                }
            }

            string details = !canPush && project.IsViewer
                ? "Viewer access: this project cannot be pushed."
                : !canPush
                    ? "Could not safely check the server project file."
                    : canAdd && revision != "missing"
                        ? "A server file already exists at this path; selecting will replace it."
                        : canAdd
                            ? "Local project; it will be linked if selected."
                            : GetProjectPushWarning(project);
            return new SharedGroupSyncItem
            {
                ProjectId = projectId,
                ProjectName = project.Namn,
                FilePath = filePath,
                ExpectedServerRevision = revision,
                IsSelected = canPush,
                CanSelect = canPush,
                Details = details,
                LocalProject = project
            };
        }).ToList();
    }

    public bool CanPushSharedGroup(GroupData rootGroup)
    {
        var (_, projects) = GetGroupContents(rootGroup);
        return rootGroup.IsOriginalOwner || projects.Any(project => project.SharedGroupId == rootGroup.Id && !project.IsViewer);
    }

    public bool PushSharedGroup(GroupData rootGroup, IEnumerable<SharedGroupSyncItem> selectedItems)
    {
        if (!rootGroup.IsShared)
        {
            PreviewVM.StatusMessage = "This group is not linked to a shared index.";
            return false;
        }
        if (!CanPushSharedGroup(rootGroup))
        {
            PreviewVM.StatusMessage = "Viewer-only users cannot push a shared group.";
            return false;
        }

        string expectedManifestRevision = rootGroup.LastSyncedRevision ?? "missing";
        SharedGroupManifest? existingManifest;
        try
        {
            string currentManifestRevision = GetSharedFileRevision(rootGroup.SharedPath!);
            if (currentManifestRevision != expectedManifestRevision)
            {
                PreviewVM.StatusMessage = "The shared group index changed since your last sync. Pull the group before pushing.";
                return false;
            }
            existingManifest = currentManifestRevision == "missing" ? null : TryReadGroupManifest(rootGroup.SharedPath);
            if (currentManifestRevision != "missing" && existingManifest == null)
                return false;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not verify the shared group index: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(PushSharedGroup));
            return false;
        }

        var (groups, projects) = GetGroupContents(rootGroup);
        bool canManageMembers = rootGroup.IsOriginalOwner || projects.Any(project => project.SharedGroupId == rootGroup.Id && !project.IsViewer);
        bool groupOneWayShare = projects.FirstOrDefault(project => project.SharedGroupId == rootGroup.Id)?.OneWayShare ?? true;
        var requested = selectedItems.Where(item => item.IsSelected && item.CanSelect).ToList();
        var pushable = new List<(ProjectData Project, string ExpectedRevision)>();
        foreach (var item in requested)
        {
            var project = item.LocalProject ?? projects.FirstOrDefault(candidate => candidate.ProjectId == item.ProjectId);
            if (project == null || !projects.Contains(project))
                continue;
            if (project.ProjectId == Guid.Empty)
                project.ProjectId = item.ProjectId;
            else if (project.ProjectId != item.ProjectId)
                continue;

            if (project.SharedGroupId != rootGroup.Id)
            {
                if (project.IsShared || !canManageMembers)
                    continue;

                project.SharedGroupId = rootGroup.Id;
                project.SharedPath = Path.Combine(Path.GetDirectoryName(rootGroup.SharedPath!)!, $"project-{project.ProjectId:N}.json");
                project.IsOriginalOwner = true;
                project.SharedRole = SharedRole.Owner;
                project.OneWayShare = groupOneWayShare;
            }
            if (!string.Equals(project.SharedPath, item.FilePath, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!project.IsViewer && !pushable.Any(entry => entry.Project == project))
                pushable.Add((project, item.ExpectedServerRevision));
        }

        if (existingManifest == null && projects.Count > 0 && pushable.Count == 0)
        {
            PreviewVM.StatusMessage = "Select at least one project before creating the shared group.";
            return false;
        }

        foreach (var group in groups)
            EnsureGroupId(group);

        try
        {
            var selectedProjectIds = new HashSet<Guid>(pushable.Select(item => item.Project.ProjectId));
            var manifest = BuildGroupManifest(rootGroup, groups, projects, selectedProjectIds);
            if (manifest.Projects.Select(entry => entry.ProjectId).Distinct().Count() != manifest.Projects.Count)
                throw new InvalidDataException("The local group contains duplicate project identities.");
            if (existingManifest != null)
                PreserveUnselectedServerProjects(manifest, existingManifest, projects, rootGroup.Id, selectedProjectIds);

            var publishedProjectIds = new HashSet<Guid>(manifest.Projects.Select(entry => entry.ProjectId));
            string manifestJson = Utils.JsonHelper.Serialize(manifest);
            var projectPayloads = pushable.Select(item => (
                Project: item.Project,
                ExpectedRevision: item.ExpectedRevision,
                Content: SerializeForPush(item.Project))).ToList();
            var writes = projectPayloads
                .Select(payload => (payload.Project.SharedPath!, payload.Content, payload.ExpectedRevision))
                .ToList();
            writes.Add((rootGroup.SharedPath!, manifestJson, expectedManifestRevision));
            WriteSharedFilesTransaction(writes);

            foreach (var payload in projectPayloads)
            {
                var project = payload.Project;
                string projectRevision = ComputeSharedTextRevision(payload.Content);
                DateTime pushedWriteUtc = DateTime.UtcNow;
                try
                {
                    pushedWriteUtc = File.GetLastWriteTimeUtc(project.SharedPath!);
                    RegisterSuppressedSharedWrite(project.SharedPath!, pushedWriteUtc);
                }
                catch (Exception ex)
                {
                    Utils.ErrorLogger.Log(ex, $"Read pushed project timestamp: {project.SharedPath}");
                }
                project.LastPushedUtc = pushedWriteUtc;
                project.LastSyncedRevision = projectRevision;
                project.HasUnpublishedChanges = false;
                try
                {
                    project.SharedSyncStatus = GetSharedFileRevision(project.SharedPath!) == projectRevision
                        ? SharedSyncState.InSync
                        : SharedSyncState.ServerAhead;
                }
                catch (Exception ex)
                {
                    project.SharedSyncStatus = SharedSyncState.Unknown;
                    Utils.ErrorLogger.Log(ex, $"Verify pushed project revision: {project.SharedPath}");
                }
                WriteSharedActivityLog(project, "pushed");
            }

            rootGroup.LastSyncedRevision = ComputeSharedTextRevision(manifestJson);
            foreach (var unpublished in Storage.StoredProjects.Where(project => project.SharedGroupId == rootGroup.Id && !publishedProjectIds.Contains(project.ProjectId)))
            {
                unpublished.SharedGroupId = null;
                unpublished.SharedPath = null;
                unpublished.LastPushedUtc = null;
                unpublished.LastPulledUtc = null;
                unpublished.LastSyncedRevision = null;
                unpublished.HasUnpublishedChanges = false;
                unpublished.IsOriginalOwner = false;
                unpublished.SharedRole = SharedRole.Owner;
                unpublished.SharedSyncStatus = SharedSyncState.Unknown;
            }
            MarkDirty(false);
            RefreshFolderWatchers();
            BuildTreeData();
            PreviewVM.StatusMessage = $"Pushed {pushable.Count} project(s) in '{rootGroup.Name}'.";
            return true;
        }
        catch (SharedGroupWriteException ex)
        {
            if (ex.RollbackIncomplete)
            {
                foreach (var item in pushable)
                {
                    item.Project.HasUnpublishedChanges = true;
                    item.Project.SharedSyncStatus = SharedSyncState.Conflicted;
                }
                PreviewVM.StatusMessage = $"Group push failed and rollback was incomplete. Verify the shared files before retrying: {ex.Message}";
            }
            else
            {
                PreviewVM.StatusMessage = $"Group push failed; completed writes were rolled back: {ex.Message}";
            }
            Utils.ErrorLogger.Log(ex, nameof(PushSharedGroup));
            BuildTreeData();
            return false;
        }
        catch (SharedFileRevisionMismatchException ex)
        {
            PreviewVM.StatusMessage = "Group push cancelled because the group index or a project changed during review. Reopen Push and review the latest versions.";
            Utils.ErrorLogger.Log(ex, nameof(PushSharedGroup));
            return false;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Group push failed: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(PushSharedGroup));
            return false;
        }
    }

    public void UnshareGroup(GroupData rootGroup)
    {
        if (rootGroup == null)
            return;

        foreach (var project in Storage.StoredProjects.Where(project => project.SharedGroupId == rootGroup.Id))
        {
            project.SharedGroupId = null;
            project.SharedPath = null;
            project.LastPushedUtc = null;
            project.LastPulledUtc = null;
            project.LastSyncedRevision = null;
            project.HasUnpublishedChanges = false;
            project.IsOriginalOwner = false;
            project.SharedRole = SharedRole.Owner;
            project.SharedSyncStatus = SharedSyncState.Unknown;
        }
        rootGroup.SharedPath = null;
        rootGroup.LastSyncedRevision = null;
        rootGroup.IsOriginalOwner = false;
        MarkDirty();
        RefreshFolderWatchers();
        BuildTreeData();
    }

    public List<SharedGroupSyncItem> GetGroupPullItems(GroupData rootGroup)
    {
        if (string.IsNullOrWhiteSpace(rootGroup.SharedPath))
            return [];

        string manifestRevision;
        SharedGroupManifest? manifest;
        try
        {
            manifestRevision = GetSharedFileRevision(rootGroup.SharedPath);
            manifest = TryReadGroupManifest(rootGroup.SharedPath);
            if (manifest == null || GetSharedFileRevision(rootGroup.SharedPath) != manifestRevision)
            {
                PreviewVM.StatusMessage = "The shared group index changed while preparing the pull preview. Try again.";
                return [];
            }
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not prepare the group pull preview: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(GetGroupPullItems));
            return [];
        }

        var items = manifest.Projects.Select(entry =>
        {
            string? path = ResolveProjectPath(rootGroup.SharedPath, entry.FileName);
            var local = Storage.StoredProjects.FirstOrDefault(project => project.ProjectId == entry.ProjectId);
            var (server, revision) = path != null ? ReadServerProjectSnapshot(path) : (null, null);
            bool identityMatches = server?.ProjectId == entry.ProjectId;
            bool linkedElsewhere = local != null && local.IsShared && local.SharedGroupId != manifest.GroupId;
            bool canSelect = server != null && identityMatches && !linkedElsewhere && revision != null;
            var differences = new List<SharedDiffEntry>();
            string details;
            if (server == null)
                details = "Server project file is missing or could not be read.";
            else if (!identityMatches)
                details = "The project file identity does not match the group index.";
            else if (linkedElsewhere)
                details = "This project is already linked to another shared group.";
            else if (local == null)
                details = "New project from server.";
            else
            {
                differences = BuildPullDiff(local, server);
                differences.RemoveAll(difference => difference.Category == "Placement");
                details = GetGroupPullDetails(local, path!, revision!, differences);
            }

            return new SharedGroupSyncItem
            {
                ProjectId = entry.ProjectId,
                ProjectName = entry.Name,
                FilePath = path ?? string.Empty,
                ExpectedServerRevision = revision ?? string.Empty,
                LocalProject = local,
                ServerProject = server,
                DiffEntries = differences,
                IsSelected = canSelect,
                CanSelect = canSelect,
                Details = details
            };
        }).ToList();

        var manifestProjectIds = new HashSet<Guid>(manifest.Projects.Select(entry => entry.ProjectId));
        var removedLocalProjects = Storage.StoredProjects
            .Where(project => project.SharedGroupId == manifest.GroupId && !manifestProjectIds.Contains(project.ProjectId))
            .ToList();
        items.AddRange(removedLocalProjects.Select(project => new SharedGroupSyncItem
        {
            ProjectId = project.ProjectId,
            ProjectName = project.Namn,
            Details = "Removed from the shared group; selecting this row unlinks it locally but keeps its project data.",
            IsSelected = true,
            CanSelect = true,
            FilePath = project.SharedPath ?? string.Empty,
            ExpectedServerRevision = string.Empty,
            LocalProject = project
        }));

        try
        {
            if (GetSharedFileRevision(rootGroup.SharedPath) != manifestRevision)
            {
                PreviewVM.StatusMessage = "The shared group index changed while preparing the pull preview. Try again.";
                return [];
            }
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not verify the group pull preview: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(GetGroupPullItems));
            return [];
        }
        return items;
    }

    public bool PullSharedGroup(GroupData rootGroup, IEnumerable<SharedGroupSyncItem> selectedItems, string expectedManifestRevision)
    {
        if (string.IsNullOrWhiteSpace(rootGroup.SharedPath))
            return false;

        try
        {
            var manifest = TryReadGroupManifest(rootGroup.SharedPath);
            if (manifest == null || GetSharedFileRevision(rootGroup.SharedPath) != expectedManifestRevision)
            {
                PreviewVM.StatusMessage = "Group pull cancelled: the shared index changed during review. Reopen Pull to review the latest version.";
                return false;
            }

            var selected = selectedItems.Where(item => item.IsSelected && item.CanSelect).ToList();
            var selectedIds = new HashSet<Guid>(selected.Select(item => item.ProjectId));
            var projectRevisions = selected
                .GroupBy(item => item.ProjectId)
                .ToDictionary(group => group.Key, group => group.First().ExpectedServerRevision);
            var keepLocalEntries = selected
                .GroupBy(item => item.ProjectId)
                .ToDictionary(group => group.Key, group => new HashSet<(string File, string Category)>(
                    group.SelectMany(item => item.DiffEntries)
                        .Where(entry => entry.KeepLocal && entry.FileKey != null)
                        .Select(entry => (entry.FileKey!, entry.Category))));
            return ApplySharedGroupManifest(manifest, rootGroup.SharedPath, selectedIds, rootGroup,
                expectedManifestRevision, projectRevisions, keepLocalEntries);
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Group pull failed: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(PullSharedGroup));
            return false;
        }
    }

    public bool ImportSharedGroup(string manifestPath)
    {
        string manifestRevision;
        try
        {
            manifestRevision = GetSharedFileRevision(manifestPath);
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not read the shared group index: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(ImportSharedGroup));
            return false;
        }

        SharedGroupManifest? manifest;
        try
        {
            manifest = TryReadGroupManifest(manifestPath);
            if (manifest == null || GetSharedFileRevision(manifestPath) != manifestRevision)
            {
                PreviewVM.StatusMessage = "The shared group index changed while importing. Try again.";
                return false;
            }
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not verify the shared group index: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(ImportSharedGroup));
            return false;
        }

        try
        {
            var rootGroup = Storage.ProjectGroups.FirstOrDefault(group => group.Id == manifest.GroupId);
            if (rootGroup == null)
            {
                rootGroup = new GroupData
                {
                    Id = manifest.GroupId,
                    Name = EnsureUniqueGroupName(manifest.Name, manifest.Category),
                    Category = manifest.Category,
                    SharedPath = manifestPath
                };
                Storage.ProjectGroups.Add(rootGroup);
            }

            var manifestProjectIds = manifest.Projects.Select(project => project.ProjectId).ToHashSet();
            var selectedProjectIds = new HashSet<Guid>(manifestProjectIds);
            selectedProjectIds.UnionWith(Storage.StoredProjects
                .Where(project => project.SharedGroupId == manifest.GroupId && !manifestProjectIds.Contains(project.ProjectId))
                .Select(project => project.ProjectId));
            bool result = ApplySharedGroupManifest(
                manifest, manifestPath, selectedProjectIds, rootGroup, manifestRevision);
            if (result)
                PreviewVM.StatusMessage = $"Imported shared group '{rootGroup.Name}'.";
            return result;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Group import failed: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(ImportSharedGroup));
            return false;
        }
    }

    private bool ApplySharedGroupManifest(SharedGroupManifest manifest, string manifestPath,
        HashSet<Guid> selectedIds, GroupData rootGroup, string manifestRevision,
        IReadOnlyDictionary<Guid, string>? expectedProjectRevisions = null,
        IReadOnlyDictionary<Guid, HashSet<(string File, string Category)>>? keepLocalEntries = null)
    {
        try
        {
            if (manifest.GroupId != rootGroup.Id)
            {
                PreviewVM.StatusMessage = "The selected shared index does not match this group.";
                return false;
            }
            if (GetSharedFileRevision(manifestPath) != manifestRevision)
            {
                PreviewVM.StatusMessage = "Group pull cancelled: the shared index changed before applying the selection.";
                return false;
            }

            var selectedEntries = manifest.Projects.Where(entry => selectedIds.Contains(entry.ProjectId)).ToList();
            var snapshots = new Dictionary<Guid, (string Path, ProjectData Server, string Revision)>();
            int failed = 0;
            foreach (var entry in selectedEntries)
            {
                string? path = ResolveProjectPath(manifestPath, entry.FileName);
                var (server, revision) = path != null ? ReadServerProjectSnapshot(path) : (null, null);
                var local = Storage.StoredProjects.FirstOrDefault(project => project.ProjectId == entry.ProjectId);
                bool linkedElsewhere = local != null && local.IsShared && local.SharedGroupId != manifest.GroupId;
                bool stalePreview = expectedProjectRevisions != null &&
                    (!expectedProjectRevisions.TryGetValue(entry.ProjectId, out var expectedRevision) || expectedRevision != revision);
                if (path == null || server == null || revision == null || server.ProjectId != entry.ProjectId || linkedElsewhere || stalePreview)
                {
                    failed++;
                    continue;
                }
                snapshots.Add(entry.ProjectId, (path, server, revision));
            }

            if (GetSharedFileRevision(manifestPath) != manifestRevision ||
                snapshots.Values.Any(snapshot => GetSharedFileRevision(snapshot.Path) != snapshot.Revision))
            {
                PreviewVM.StatusMessage = "Group pull cancelled: the index or a project changed during review. Reopen Pull to review the latest version.";
                return false;
            }

            var groupMap = ApplyManifestGroups(manifest, manifestPath);
            int merged = 0;
            int added = 0;
            foreach (var entry in selectedEntries)
            {
                if (!snapshots.TryGetValue(entry.ProjectId, out var snapshot) ||
                    !groupMap.TryGetValue(entry.GroupId, out var localGroup))
                    continue;

                var local = Storage.StoredProjects.FirstOrDefault(project => project.ProjectId == entry.ProjectId);
                if (local == null)
                {
                    if (GetSharedFileRevision(snapshot.Path) != snapshot.Revision)
                    {
                        failed++;
                        continue;
                    }
                    local = snapshot.Server;
                    string importedName = MakeUniqueSharedProjectName(entry.Name);
                    local.Namn = importedName;
                    foreach (var file in local.StoredFiles)
                        file.Uppdrag = importedName;
                    local.HasUnpublishedChanges = false;
                    local.SharedSyncStatus = SharedSyncState.InSync;
                    Storage.StoredProjects.Add(local);
                    added++;
                }
                else
                {
                    string? previousSharedPath = local.SharedPath;
                    local.SharedPath = snapshot.Path;
                    HashSet<(string File, string Category)>? projectKeepLocal = null;
                    if (keepLocalEntries != null && keepLocalEntries.TryGetValue(entry.ProjectId, out var selectedKeepLocal))
                        projectKeepLocal = selectedKeepLocal;
                    if (!MergeProject(local, snapshot.Server, projectKeepLocal, snapshot.Revision))
                    {
                        local.SharedPath = previousSharedPath;
                        failed++;
                        continue;
                    }
                    merged++;
                }

                local.ProjectId = entry.ProjectId;
                local.SharedGroupId = manifest.GroupId;
                local.SharedPath = snapshot.Path;
                local.Category = localGroup.Category;
                local.Parent = localGroup.Name;
                local.OneWayShare = snapshot.Server.OneWayShare;
                if (!local.IsOriginalOwner)
                    local.SharedRole = snapshot.Server.OneWayShare ? SharedRole.Viewer : SharedRole.Owner;
                local.LastSyncedRevision = snapshot.Revision;
                try { local.LastPushedUtc = File.GetLastWriteTimeUtc(snapshot.Path); }
                catch (Exception ex) { Utils.ErrorLogger.Log(ex, $"Read shared group project timestamp: {snapshot.Path}"); }
                local.LastPulledUtc = DateTime.UtcNow;
                WriteSharedActivityLog(local, "group pull");
            }

            var manifestProjectIds = new HashSet<Guid>(manifest.Projects.Select(project => project.ProjectId));
            var removedLocalProjects = Storage.StoredProjects
                .Where(project => project.SharedGroupId == manifest.GroupId && !manifestProjectIds.Contains(project.ProjectId))
                .ToList();
            foreach (var removed in removedLocalProjects.Where(project => selectedIds.Contains(project.ProjectId)))
            {
                removed.SharedGroupId = null;
                removed.SharedPath = null;
                removed.LastPushedUtc = null;
                removed.LastPulledUtc = null;
                removed.LastSyncedRevision = null;
                removed.HasUnpublishedChanges = false;
                removed.IsOriginalOwner = false;
                removed.SharedRole = SharedRole.Owner;
                removed.SharedSyncStatus = SharedSyncState.Unknown;
            }

            bool allProjectsSelected = manifest.Projects.All(entry => selectedIds.Contains(entry.ProjectId));
            bool allRemovedProjectsSelected = removedLocalProjects
                .All(project => selectedIds.Contains(project.ProjectId));
            bool indexNeedsFullPull = rootGroup.LastSyncedRevision != manifestRevision &&
                (!allProjectsSelected || !allRemovedProjectsSelected || failed > 0);
            if (!indexNeedsFullPull)
                rootGroup.LastSyncedRevision = manifestRevision;

            MarkDirty(false);
            RefreshFolderWatchers();
            BuildTreeData();
            SetProjectlist();
            if (GetSharedFileRevision(manifestPath) != manifestRevision)
            {
                PreviewVM.StatusMessage = "Group pull applied the reviewed snapshot, but the shared index changed during the operation. Pull again before pushing.";
                return false;
            }

            string summary = $"Group pull finished: {added} added, {merged} updated";
            if (failed > 0)
                summary += $", {failed} failed";
            if (indexNeedsFullPull)
                summary += ". Pull all group projects before pushing";
            PreviewVM.StatusMessage = summary + ".";
            return failed == 0;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Group pull failed: {ex.Message}";
            Utils.ErrorLogger.Log(ex, nameof(ApplySharedGroupManifest));
            return false;
        }
    }

    private Dictionary<Guid, GroupData> ApplyManifestGroups(SharedGroupManifest manifest, string manifestPath)
    {
        var localGroups = new Dictionary<Guid, GroupData>();
        foreach (var entry in manifest.Groups.OrderBy(entry => entry.ParentId.HasValue ? 1 : 0).ThenBy(entry => entry.SortOrder))
        {
            GroupData? group = Storage.ProjectGroups.FirstOrDefault(candidate => candidate.Id == entry.Id);
            if (group == null)
            {
                group = new GroupData { Id = entry.Id };
                Storage.ProjectGroups.Add(group);
            }

            group.Name = EnsureUniqueGroupName(entry.Name, entry.Category, group);
            group.Category = entry.Category;
            group.SortOrder = entry.SortOrder;
            group.ColorTag = entry.ColorTag;
            group.ParentGroup = entry.ParentId is Guid parentId && localGroups.TryGetValue(parentId, out var parent)
                ? parent.Name
                : null;
            group.SharedPath = entry.Id == manifest.GroupId ? manifestPath : group.SharedPath;
            localGroups[entry.Id] = group;
        }
        return localGroups;
    }

    private SharedGroupManifest BuildGroupManifest(GroupData rootGroup, List<GroupData> groups,
        List<ProjectData> projects, HashSet<Guid> selectedProjectIds)
    {
        var manifest = new SharedGroupManifest
        {
            GroupId = rootGroup.Id,
            Name = rootGroup.Name,
            Category = rootGroup.Category,
            Groups = groups.Select(group => new SharedGroupEntry
            {
                Id = group.Id,
                ParentId = groups.FirstOrDefault(candidate => candidate.Name == group.ParentGroup && candidate.Category == group.Category)?.Id,
                Name = group.Name,
                Category = group.Category,
                SortOrder = group.SortOrder,
                ColorTag = group.ColorTag
            }).ToList()
        };

        foreach (var project in projects)
        {
            if (project.SharedGroupId != rootGroup.Id || string.IsNullOrWhiteSpace(project.SharedPath) ||
                (!selectedProjectIds.Contains(project.ProjectId) && !File.Exists(project.SharedPath)))
                continue;

            var group = groups.FirstOrDefault(candidate => candidate.Name == project.Parent && candidate.Category == project.Category);
            if (group == null)
                continue;

            manifest.Projects.Add(new SharedGroupProjectEntry
            {
                ProjectId = project.ProjectId,
                GroupId = group.Id,
                Name = project.Namn,
                FileName = Path.GetFileName(project.SharedPath)
            });
        }

        return manifest;
    }

    private void PreserveUnselectedServerProjects(SharedGroupManifest localManifest, SharedGroupManifest remoteManifest,
        List<ProjectData> localGroupProjects, Guid rootGroupId, HashSet<Guid> selectedProjectIds)
    {
        var includedGroupIds = new HashSet<Guid>(localManifest.Groups.Select(entry => entry.Id));
        var remoteGroups = remoteManifest.Groups.ToDictionary(entry => entry.Id);
        var requiredRemoteGroupIds = new HashSet<Guid>();

        void IncludeRemoteGroup(Guid groupId)
        {
            if (includedGroupIds.Contains(groupId) || !requiredRemoteGroupIds.Add(groupId) || !remoteGroups.TryGetValue(groupId, out var group))
                return;
            if (group.ParentId is Guid parentId)
                IncludeRemoteGroup(parentId);
            localManifest.Groups.Add(group);
            includedGroupIds.Add(groupId);
        }

        foreach (var remoteProject in remoteManifest.Projects)
        {
            if (selectedProjectIds.Contains(remoteProject.ProjectId))
                continue;

            var localProject = Storage.StoredProjects.FirstOrDefault(project => project.ProjectId == remoteProject.ProjectId);
            if (localProject != null && localProject.SharedGroupId == rootGroupId && !localGroupProjects.Contains(localProject))
                continue;

            localManifest.Projects.RemoveAll(entry => entry.ProjectId == remoteProject.ProjectId);
            localManifest.Projects.Add(remoteProject);
            IncludeRemoteGroup(remoteProject.GroupId);
        }
    }

    private (List<GroupData> Groups, List<ProjectData> Projects) GetGroupContents(GroupData rootGroup)
    {
        var groups = Storage.ProjectGroups
            .Where(group => group.Id == rootGroup.Id ||
                (group.ParentGroup == rootGroup.Name && group.Category == rootGroup.Category))
            .ToList();
        var groupNames = new HashSet<string>(groups.Select(group => group.Name), StringComparer.OrdinalIgnoreCase);
        var projects = Storage.StoredProjects
            .Where(project => project.Category == rootGroup.Category && project.Parent != null && groupNames.Contains(project.Parent))
            .ToList();
        return (groups, projects);
    }

    private SharedGroupManifest? TryReadGroupManifest(string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            PreviewVM.StatusMessage = "Shared group index was not found.";
            return null;
        }

        try
        {
            var manifest = Utils.JsonHelper.Deserialize<SharedGroupManifest>(File.ReadAllText(manifestPath));
            if (manifest == null || manifest.Version != 1 || manifest.GroupId == Guid.Empty ||
                manifest.Groups == null || manifest.Projects == null ||
                !manifest.Groups.Any(group => group.Id == manifest.GroupId))
            {
                PreviewVM.StatusMessage = "The selected file is not a valid shared-group index.";
                return null;
            }

            var groupIds = manifest.Groups.Select(group => group.Id).ToHashSet();
            var projectIds = new HashSet<Guid>();
            if (groupIds.Count != manifest.Groups.Count || groupIds.Contains(Guid.Empty) ||
                manifest.Projects.Any(project => project.ProjectId == Guid.Empty || !projectIds.Add(project.ProjectId) ||
                    !groupIds.Contains(project.GroupId) || string.IsNullOrWhiteSpace(project.FileName) ||
                    !string.Equals(Path.GetFileName(project.FileName), project.FileName, StringComparison.Ordinal)))
            {
                PreviewVM.StatusMessage = "The shared-group index contains invalid or duplicate entries.";
                return null;
            }
            return manifest;
        }
        catch (Exception ex)
        {
            PreviewVM.StatusMessage = $"Could not read shared group index: {ex.Message}";
            Utils.ErrorLogger.Log(ex, $"TryReadGroupManifest({manifestPath})");
            return null;
        }
    }

    private static string? ResolveProjectPath(string manifestPath, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            return null;

        string directory = Path.GetFullPath(Path.GetDirectoryName(manifestPath)!);
        string path = Path.GetFullPath(Path.Combine(directory, fileName));
        string relative = Path.GetRelativePath(directory, path);
        return Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? null
            : path;
    }

    private string MakeUniqueSharedProjectName(string name)
    {
        string baseName = name.EndsWith("-shared", StringComparison.OrdinalIgnoreCase) ? name : name + "-shared";
        string candidate = baseName;
        int suffix = 2;
        while (Storage.StoredProjects.Any(project => string.Equals(project.Namn, candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = $"{baseName} ({suffix++})";
        return candidate;
    }

    private string GetGroupPullDetails(ProjectData local, string path, string serverRevision,
        List<SharedDiffEntry> differences)
    {
        string summary = BuildPullSummary(differences);
        try
        {
            bool serverChanged = local.LastSyncedRevision != null
                ? serverRevision != local.LastSyncedRevision
                : local.LastPushedUtc is DateTime baseline && File.GetLastWriteTimeUtc(path) > baseline.AddSeconds(5);
            if (serverChanged)
            {
                bool localChanged = local.HasUnpublishedChanges ||
                    local.SharedSyncStatus is SharedSyncState.LocalAhead or SharedSyncState.Conflicted;
                return (localChanged ? "Conflict: local and server have changed. " : "Server has newer changes. ") + summary;
            }
        }
        catch (Exception ex)
        {
            Utils.ErrorLogger.Log(ex, $"GetGroupPullDetails({path})");
        }
        return summary;
    }

    private string GetProjectPushWarning(ProjectData project)
    {
        if (string.IsNullOrWhiteSpace(project.SharedPath))
            return "No shared project file is linked.";
        if (!File.Exists(project.SharedPath))
            return "Server project file is missing; the next push will create it.";
        try
        {
            if (project.LastSyncedRevision != null)
            {
                if (GetSharedFileRevision(project.SharedPath) != project.LastSyncedRevision)
                    return "Server project content changed since the last sync; pushing may overwrite newer content.";
            }
            else if (project.LastPushedUtc is DateTime lastPush)
            {
                if (File.GetLastWriteTimeUtc(project.SharedPath) > lastPush.AddSeconds(5))
                    return "Server copy changed after your last sync; pushing may overwrite newer content.";
            }
            else
            {
                return "Server file exists without a sync baseline; pushing may overwrite its content.";
            }
        }
        catch (Exception ex)
        {
            Utils.ErrorLogger.Log(ex, $"GetProjectPushWarning({project.SharedPath})");
            return "Could not check the server project revision.";
        }
        return project.SharedSyncStatus == SharedSyncState.InSync ? "Server is currently in sync." : "Ready to push local changes.";
    }

    private static void EnsureGroupId(GroupData group)
    {
        if (group.Id == Guid.Empty)
            group.Id = Guid.NewGuid();
    }

    private static void EnsureProjectId(ProjectData project)
    {
        if (project.ProjectId == Guid.Empty)
            project.ProjectId = Guid.NewGuid();
    }

    private static void WriteSharedFilesTransaction(List<(string Path, string Content, string ExpectedRevision)> writes)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var write in writes)
        {
            if (!paths.Add(Path.GetFullPath(write.Path)))
                throw new InvalidDataException("A group push contains duplicate shared file paths.");
        }

        var locks = new List<FileStream>();
        var originalBytes = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        var written = new List<(string Path, string Revision)>();
        try
        {
            foreach (string path in paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("The shared path has no parent directory.");
                Directory.CreateDirectory(directory);
                locks.Add(new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }

            foreach (var write in writes)
            {
                byte[]? previous = File.Exists(write.Path) ? File.ReadAllBytes(write.Path) : null;
                string currentRevision = previous == null ? "missing" : ComputeSharedTextRevision(previous);
                if (currentRevision != write.ExpectedRevision)
                    throw new SharedFileRevisionMismatchException();
                originalBytes.Add(write.Path, previous);
            }

            foreach (var write in writes)
            {
                WriteAtomic(write.Path, write.Content);
                written.Add((write.Path, ComputeSharedTextRevision(Encoding.UTF8.GetBytes(write.Content))));
            }
        }
        catch (Exception operationException)
        {
            if (written.Count == 0)
                throw;

            var rollbackFailures = new List<Exception>();
            foreach (var completed in written.AsEnumerable().Reverse())
            {
                try
                {
                    byte[] current = File.ReadAllBytes(completed.Path);
                    if (ComputeSharedTextRevision(current) != completed.Revision)
                        throw new IOException($"'{completed.Path}' changed after this group push wrote it; it was not rolled back.");

                    byte[]? previous = originalBytes[completed.Path];
                    if (previous == null)
                        File.Delete(completed.Path);
                    else
                        WriteAtomicBytes(completed.Path, previous);
                }
                catch (Exception rollbackException)
                {
                    rollbackFailures.Add(rollbackException);
                }
            }

            if (rollbackFailures.Count > 0)
            {
                var errors = new List<Exception> { operationException };
                errors.AddRange(rollbackFailures);
                throw new SharedGroupWriteException(
                    "Some project or index files may still contain this group's attempted changes.",
                    rollbackIncomplete: true, new AggregateException(errors));
            }

            throw new SharedGroupWriteException(
                "No partial group changes remain on the server.",
                rollbackIncomplete: false, operationException);
        }
        finally
        {
            foreach (var writeLock in locks.AsEnumerable().Reverse())
                writeLock.Dispose();
        }
    }

    private static void WriteAtomic(string path, string content) =>
        WriteAtomicBytes(path, Encoding.UTF8.GetBytes(content));

    private static void WriteAtomicBytes(string path, byte[] content)
    {
        string directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("The shared path has no parent directory.");
        Directory.CreateDirectory(directory);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, content);
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch (Exception cleanupException)
            {
                Utils.ErrorLogger.Log(cleanupException, $"Cleanup atomic write temp file: {temporaryPath}");
            }
            throw;
        }
    }

    private static void WriteAtomicIfRevision(string path, string content, string expectedRevision)
    {
        string directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("The shared path has no parent directory.");
        Directory.CreateDirectory(directory);
        using var writeLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (GetSharedFileRevision(path) != expectedRevision)
            throw new SharedFileRevisionMismatchException();
        WriteAtomic(path, content);
    }

    private sealed class SharedFileRevisionMismatchException : IOException
    {
    }

    private sealed class SharedGroupWriteException : IOException
    {
        public bool RollbackIncomplete { get; }

        public SharedGroupWriteException(string message, bool rollbackIncomplete, Exception innerException)
            : base(message, innerException)
        {
            RollbackIncomplete = rollbackIncomplete;
        }
    }
}
