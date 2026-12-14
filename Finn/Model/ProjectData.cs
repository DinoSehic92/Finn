using CommunityToolkit.Mvvm.ComponentModel;
using Finn.Utils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.Json.Serialization;

namespace Finn.Model
{
    /// <summary>
    /// Represents a project and its associated metadata, files, and folders.
    /// </summary>
    public class ProjectData : ObservableObject
    {
        /// <summary>
        /// Gets or sets the collection of stored files for the project.
        /// In the flat model this includes both top-level files and appended files.
        /// </summary>
        public BulkObservableCollection<FileData> StoredFiles { get; set; } = new BulkObservableCollection<FileData>();

        /// <summary>
        /// Returns all files in the project.
        /// Equivalent to <see cref="StoredFiles"/> after migration.
        /// </summary>
        [JsonIgnore]
        public IEnumerable<FileData> AllFiles => StoredFiles;

        /// <summary>
        /// Migrates legacy nested <see cref="FileData.AppendedFiles"/> into
        /// the flat <see cref="StoredFiles"/> list with <see cref="FileData.ParentNamn"/>
        /// set. Call once after deserialization. Safe to call multiple times.
        /// </summary>
        public void FlattenAppendedFiles()
        {
            var toAdd = new List<FileData>();

            foreach (var parent in StoredFiles.ToList())
            {
                if (parent.AppendedFiles.Count == 0) continue;

                foreach (var child in parent.AppendedFiles)
                {
                    child.ParentNamn = parent.Namn;
                    child.ParentFile = parent;
                    toAdd.Add(child);
                }

                parent.AppendedFiles.Clear();
            }

            if (toAdd.Count > 0)
                StoredFiles.AddRange(toAdd);
        }

        /// <summary>
        /// Resolves <see cref="FileData.ParentFile"/> back-references from
        /// <see cref="FileData.ParentNamn"/> after loading from JSON.
        /// </summary>
        public void WireParentReferences()
        {
            var parentGroups = StoredFiles
                .Where(f => !f.IsAppendedFile)
                .GroupBy(f => f.Namn, System.StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), System.StringComparer.OrdinalIgnoreCase);

            foreach (var file in StoredFiles)
            {
                if (!file.IsAppendedFile)
                {
                    file.ParentFile = null;
                    continue;
                }

                if (!parentGroups.TryGetValue(file.ParentNamn, out var matches) || matches.Count != 1)
                {
                    // Broken or ambiguous parent reference:
                    // promote the file to top-level instead of silently binding
                    // to an arbitrary same-name parent.
                    file.ParentNamn = string.Empty;
                    file.ParentFile = null;
                    file.RefreshParentRelationshipState();
                    continue;
                }

                file.ParentFile = matches[0];
                file.RefreshParentRelationshipState();
            }
        }

        private string namn = string.Empty;
        /// <summary>Stable identity used to match the project in shared-group manifests.</summary>
        public Guid ProjectId { get; set; } = Guid.NewGuid();

        /// <summary>Local shared-group root ID, or null when the project is not group-shared.</summary>
        public Guid? SharedGroupId { get; set; }

        /// <summary>
        /// Gets or sets the project name.
        /// </summary>
        public string Namn
        {
            get => namn;
            set { namn = value; RaisePropertyChanged(nameof(Namn)); }
        }

        private string category = "Project";
        /// <summary>
        /// Gets or sets the project category.
        /// </summary>
        public string Category
        {
            get => category;
            set { category = value; RaisePropertyChanged(nameof(Category)); }
        }

        private string? parent;
        /// <summary>
        /// Gets or sets the parent project name.
        /// </summary>
        public string? Parent
        {
            get => parent;
            set { parent = value; RaisePropertyChanged(nameof(Parent)); }
        }

        private string colorTag = string.Empty;
        /// <summary>
        /// Gets or sets the color tag name for the project (e.g. "Blue", "Green").
        /// Empty string means no color is set. Matches the file tag color palette.
        /// </summary>
        public string ColorTag
        {
            get => colorTag;
            set { colorTag = value ?? string.Empty; RaisePropertyChanged(nameof(ColorTag)); }
        }

        private string reviewFolder = string.Empty;
        /// <summary>
        /// Gets or sets the folder where review exports are stored.
        /// When empty, a default path is used.
        /// </summary>
        public string ReviewFolder
        {
            get => reviewFolder;
            set { reviewFolder = value ?? string.Empty; RaisePropertyChanged(nameof(ReviewFolder)); }
        }

        private string versionSuffix = "v";
        /// <summary>
        /// Gets or sets the prefix used to detect version suffixes in file names.
        /// Defaults to "v" so files ending in e.g. "v1", "v2" are grouped automatically on import.
        /// </summary>
        public string VersionSuffix
        {
            get => versionSuffix;
            set { versionSuffix = string.IsNullOrWhiteSpace(value) ? "v" : value.Trim(); RaisePropertyChanged(nameof(VersionSuffix)); }
        }

        private List<string> filetypes = new List<string>();
        /// <summary>
        /// Gets or sets the list of file types in the project.
        /// </summary>
        public List<string> Filetypes
        {
            get => filetypes;
            set { filetypes = value; RaisePropertyChanged(nameof(Filetypes)); }
        }

        private ObservableCollection<string> filetypesTree = new ObservableCollection<string>();
        /// <summary>
        /// Gets or sets the tree of file types in the project.
        /// </summary>
        public ObservableCollection<string> FiletypesTree
        {
            get => filetypesTree;
            set { filetypesTree = value; RaisePropertyChanged(nameof(FiletypesTree)); }
        }

        private ObservableCollection<FolderData> folders = new ObservableCollection<FolderData>();
        /// <summary>
        /// Gets or sets the collection of folders in the project.
        /// </summary>
        public ObservableCollection<FolderData> Folders
        {
            get => folders;
            set { folders = value; RaisePropertyChanged(nameof(Folders)); }
        }

        private static readonly bool[] DefaultMetaValues = [true, false, true, true, true, false, false, false, true, true, true, false, false, false, false, false, false, false];
        private bool[] metaValues = (bool[])DefaultMetaValues.Clone();

        private bool GetMeta(int index) => metaValues[index];
        /// <summary>Returns column visibility for the given index (0-based). Safe for diff comparisons.</summary>
        public bool GetMetaValue(int index) => index >= 0 && index < metaValues.Length && metaValues[index];
        /// <summary>Sets column visibility for the given index (0-based). Used during merge.</summary>
        public void SetMetaValue(int index, bool value)
        {
            if (index >= 0 && index < metaValues.Length)
            {
                metaValues[index] = value;
                RaisePropertyChanged($"Meta_{index + 1}");
            }
        }
        private void SetMeta(int index, bool value, [System.Runtime.CompilerServices.CallerMemberName] string? propName = null)
        {
            metaValues[index] = value;
            RaisePropertyChanged(propName!);
        }

        /// <summary>Column visibility: Name (Namn).</summary>
        public bool Meta_1 { get => GetMeta(0); set => SetMeta(0, value); }
        /// <summary>Column visibility: (reserved).</summary>
        public bool Meta_2 { get => GetMeta(1); set => SetMeta(1, value); }
        /// <summary>Column visibility: Filtyp (file type).</summary>
        public bool Meta_3 { get => GetMeta(2); set => SetMeta(2, value); }
        /// <summary>Column visibility: Uppdrag (project/assignment).</summary>
        public bool Meta_4 { get => GetMeta(3); set => SetMeta(3, value); }
        /// <summary>Column visibility: Tagg (tag).</summary>
        public bool Meta_5 { get => GetMeta(4); set => SetMeta(4, value); }
        /// <summary>Column visibility: Färg (color).</summary>
        public bool Meta_6 { get => GetMeta(5); set => SetMeta(5, value); }
        /// <summary>Column visibility: Handling (action).</summary>
        public bool Meta_7 { get => GetMeta(6); set => SetMeta(6, value); }
        /// <summary>Column visibility: Status.</summary>
        public bool Meta_8 { get => GetMeta(7); set => SetMeta(7, value); }
        /// <summary>Column visibility: Datum (date).</summary>
        public bool Meta_9 { get => GetMeta(8); set => SetMeta(8, value); }
        /// <summary>Column visibility: Ritningstyp (drawing type).</summary>
        public bool Meta_10 { get => GetMeta(9); set => SetMeta(9, value); }
        /// <summary>Column visibility: Beskrivning 1 (description 1).</summary>
        public bool Meta_11 { get => GetMeta(10); set => SetMeta(10, value); }
        /// <summary>Column visibility: Beskrivning 2 (description 2).</summary>
        public bool Meta_12 { get => GetMeta(11); set => SetMeta(11, value); }
        /// <summary>Column visibility: Beskrivning 3 (description 3).</summary>
        public bool Meta_13 { get => GetMeta(12); set => SetMeta(12, value); }
        /// <summary>Column visibility: Beskrivning 4 (description 4).</summary>
        public bool Meta_14 { get => GetMeta(13); set => SetMeta(13, value); }
        /// <summary>Column visibility: Revidering (revision).</summary>
        public bool Meta_15 { get => GetMeta(14); set => SetMeta(14, value); }
        /// <summary>Column visibility: Sökväg (file path).</summary>
        public bool Meta_16 { get => GetMeta(15); set => SetMeta(15, value); }
        /// <summary>Column visibility: Active version.</summary>
        public bool Meta_17 { get => GetMeta(16); set => SetMeta(16, value); }
        /// <summary>Column visibility: Latest version.</summary>
        public bool Meta_18 { get => GetMeta(17); set => SetMeta(17, value); }

        public bool[] MetaCheckDefault = [true, false, true, true, true, false, false, false, true, true, true, false, false, false, false, false, false, false];

        public List<string>? AllowedTypes
        {
            get
            {
                if (Category == "Project")
                    return new List<string>() {"Drawing", "Document", "Other"};

                if (Category == "Library")
                {
                    return new List<string>() { "Drawing", "Document", "Bridges", "Maintenance", "Assesment", "Tunnels", "Legacy", "General", "Loads", "Concrete", "Steel", "Composite", "Timber", "FEM", "Mechanics", "Dynamics", "Geotechnics", "Other" };
                }
                if (Category == "Archive")
                {
                    return new List<string>() { "Drawing", "Document", "Portal Frame", "Slab", "Beam", "Composite", "Concrete deck", "Integral", "Steel", "Post tension", "Substructure", "Other" };
                }
                else
                {
                    return null;
                }
            }
        }

        public void SetDefaultMeta()
        {
            if (MetaCheckDefault.Length < 18)
                MetaCheckDefault = [true, false, true, true, true, false, false, false, true, true, true, false, false, false, false, false, false, false];

            for (int i = 0; i < 18; i++)
                metaValues[i] = MetaCheckDefault[i];

            for (int i = 1; i <= 18; i++)
                RaisePropertyChanged($"Meta_{i}");
        }

        public void Newfile(string filepath, string type="New", bool fromFolder = false, string? syncFolder = null)
        {
            if (StoredFiles.Any(x => x.Sökväg == filepath))
                return;

            string fileName = System.IO.Path.GetFileNameWithoutExtension(filepath);
            var existing = StoredFiles.FirstOrDefault(x => !x.IsAppendedFile && x.Namn == fileName);
            if (existing != null)
            {
                existing.AddVersion(filepath, "NEW");
                return;
            }

            StoredFiles.Add(new FileData
            {
                Namn = fileName,
                Filtyp = type,
                Uppdrag = Namn,
                IsFromFolder = fromFolder,
                SyncFolder = syncFolder,
                Sökväg = filepath
            });
            SetFiletypeList();
        }

        /// <summary>
        /// Adds multiple files in a single batch, firing only one collection-change
        /// notification and one <see cref="SetFiletypeList"/> call.
        /// Callers are responsible for duplicate/version checking before calling this.
        /// </summary>
        public void AddFiles(IEnumerable<FileData> files)
        {
            StoredFiles.AddRange(files);
            SetFiletypeList();
        }

        public void RemoveFile(FileData file)
        {
            StoredFiles.Remove(file);
        }

        public void SetFiletypeList()
        {
            Filetypes.Clear();
            FiletypesTree.Clear();

            // Matches the badge-count predicate in MainViewModel.TreeView.cs:
            // group children are real files and must be included; group headers
            // and directly-attached appended children are excluded.
            var topLevel = StoredFiles.Where(x => !x.IsGroup && !x.IsStyledAsAttached);
            List<string> filetypes = topLevel.Select(x=>x.Filtyp).Distinct().ToList();

            filetypes.Sort();

            foreach (string filetype in filetypes)
            {
                Filetypes.Add(filetype);

                int nrFiles = topLevel.Where(x => x.Filtyp == filetype).Count();
                FiletypesTree.Add(filetype + "\t" + "(" + nrFiles + ")" + "\t\t\t\t\t\t\t\t\t" + Namn);
            }
        }


        /// <summary>
        /// Returns all direct children of <paramref name="parent"/> in
        /// <see cref="StoredFiles"/> order.
        /// </summary>
        public IReadOnlyList<FileData> GetChildren(FileData parent) =>
            GetChildren(parent.Namn);

        /// <summary>
        /// Returns all direct children of the file name <paramref name="parentName"/>
        /// in <see cref="StoredFiles"/> order.
        /// </summary>
        public IReadOnlyList<FileData> GetChildren(string parentName) =>
            StoredFiles
                .Where(f => string.Equals(f.ParentNamn, parentName, StringComparison.OrdinalIgnoreCase))
                .ToList();

        /// <summary>
        /// Refreshes <see cref="FileData.HasChildren"/> on every top-level file
        /// by checking whether any child file references it via <see cref="FileData.ParentNamn"/>.
        /// Also computes <see cref="FileData.IsLastChild"/> for each child so the
        /// vertical spine can be truncated on the last sibling.
        /// </summary>
        public void RefreshHasChildren()
        {
            // Group children by parent name
            var childGroups = StoredFiles
                .Where(f => f.IsAppendedFile)
                .GroupBy(f => f.ParentNamn, System.StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Namn).ToList(), System.StringComparer.OrdinalIgnoreCase);

            foreach (var file in StoredFiles)
            {
                if (!file.IsAppendedFile)
                {
                    var children = childGroups.GetValueOrDefault(file.Namn);
                    int count = children?.Count ?? 0;
                    file.HasChildren = count > 0;
                    file.ChildFileCount = count;
                    if (!file.HasChildren)
                        file.IsExpanded = false;
                }
            }

            // Mark the last child in each sibling group
            foreach (var group in childGroups.Values)
            {
                for (int i = 0; i < group.Count; i++)
                    group[i].IsLastChild = i == group.Count - 1;
            }
        }

        private ObservableCollection<TodoItem> todoItems = new();
        /// <summary>
        /// Per-project to-do list. Serialized with the project JSON.
        /// </summary>
        public ObservableCollection<TodoItem> TodoItems
        {
            get => todoItems;
            set { todoItems = value ?? new(); RaisePropertyChanged(nameof(TodoItems)); }
        }

        private string? sharedPath;
        /// <summary>
        /// UNC/network path to the shared copy of this project.
        /// When set, the project supports Push/Pull operations.
        /// Persisted to local Projects.json. Stripped from server
        /// files by <see cref="ViewModels.MainViewModel.WriteFiltered"/>.
        /// </summary>
        public string? SharedPath
        {
            get => sharedPath;
            set { sharedPath = value; RaisePropertyChanged(nameof(SharedPath)); RaisePropertyChanged(nameof(IsShared)); }
        }

        private DateTime? lastPushedUtc;
        /// <summary>
        /// UTC timestamp of the last known server-file write that this local
        /// project has incorporated as its sync baseline. This is updated after
        /// successful pushes and also after imports/merges so conflict detection
        /// and sync-state logic can compare later server writes against a stable
        /// baseline. Persisted to local Projects.json. Stripped from server files.
        /// </summary>
        public DateTime? LastPushedUtc
        {
            get => lastPushedUtc;
            set { lastPushedUtc = value; RaisePropertyChanged(nameof(LastPushedUtc)); }
        }

        private DateTime? lastPulledUtc;
        /// <summary>
        /// UTC timestamp of the last successful pull/merge from the server.
        /// Persisted to local Projects.json. Stripped from server files.
        /// </summary>
        public DateTime? LastPulledUtc
        {
            get => lastPulledUtc;
            set { lastPulledUtc = value; RaisePropertyChanged(nameof(LastPulledUtc)); }
        }

        /// <summary>SHA-256 revision of the last server snapshot synchronized by this local project.</summary>
        public string? LastSyncedRevision { get; set; }

        /// <summary>True when local changes still need to be pushed to the shared copy.</summary>
        public bool HasUnpublishedChanges { get; set; }

        /// <summary>True when this project is linked to a shared server copy.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsShared => !string.IsNullOrEmpty(SharedPath);

        private SharedSyncState _sharedSyncState = SharedSyncState.Unknown;
        /// <summary>
        /// Sync status relative to the server file. Updated on startup,
        /// after push/pull, and when the file watcher detects changes.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public SharedSyncState SharedSyncStatus
        {
            get => _sharedSyncState;
            set { _sharedSyncState = value; RaisePropertyChanged(nameof(SharedSyncStatus)); RaisePropertyChanged(nameof(SharedSyncIcon)); }
        }

        /// <summary>
        /// Unicode indicator for the tree view: ✓ in sync, ↓ server ahead, ↑ local ahead, ⇅ both changed, ? unknown.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string SharedSyncIcon => SharedSyncStatus switch
        {
            SharedSyncState.InSync => "✓",
            SharedSyncState.ServerAhead => "↓",
            SharedSyncState.LocalAhead => "↑",
            SharedSyncState.Conflicted => "⇅",
            SharedSyncState.ServerMissing => "✕",
            _ => "⇄"
        };

        /// <summary>
        /// Fluent icon symbol name for the sync status, used by the tree view.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? SharedSyncIconSymbol => SharedSyncStatus switch
        {
            SharedSyncState.InSync => "Checkmark",
            SharedSyncState.ServerAhead => "ArrowDown",
            SharedSyncState.LocalAhead => "ArrowUp",
            SharedSyncState.Conflicted => "ArrowSync",
            SharedSyncState.ServerMissing => "DismissCircle",
            _ => "ArrowSync"
        };

        private bool _oneWayShare = true;
        /// <summary>
        /// When true, this project is shared in one-way (read-only) mode.
        /// Viewers can pull but cannot push. Serialized to the server JSON
        /// so importers know the sharing mode.
        /// </summary>
        public bool OneWayShare
        {
            get => _oneWayShare;
            set { _oneWayShare = value; RaisePropertyChanged(nameof(OneWayShare)); }
        }

        private SharedRole _sharedRole = SharedRole.Owner;
        /// <summary>
        /// Local-only role for this shared project. Owners can push and pull;
        /// viewers can only pull. Stripped from server files.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public SharedRole SharedRole
        {
            get => _sharedRole;
            set { _sharedRole = value; RaisePropertyChanged(nameof(SharedRole)); RaisePropertyChanged(nameof(IsViewer)); }
        }

        /// <summary>True when the local user is a viewer (read-only) on this shared project.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsViewer => SharedRole == SharedRole.Viewer;

        private bool _isOriginalOwner;
        /// <summary>
        /// True when this machine created the shared project (i.e. called MakeProjectShared).
        /// Only the original owner may change the sharing mode (one-way vs collaborative).
        /// Local-only — persisted in local Projects.json but stripped from the server file.
        /// </summary>
        public bool IsOriginalOwner
        {
            get => _isOriginalOwner;
            set { _isOriginalOwner = value; RaisePropertyChanged(nameof(IsOriginalOwner)); }
        }

        private void RaisePropertyChanged(string propName)
        {
            OnPropertyChanged(propName);
        }
    }

    /// <summary>Role of the local user relative to a shared project.</summary>
    public enum SharedRole
    {
        /// <summary>Full access — can push and pull.</summary>
        Owner,
        /// <summary>Read-only — can pull but not push. Annotations are stored in viewer-local layers.</summary>
        Viewer,
    }

    /// <summary>Sync state of a shared project relative to its server file.</summary>
    public enum SharedSyncState
    {
        /// <summary>Not yet checked.</summary>
        Unknown,
        /// <summary>Local and server are in sync (server timestamp ≤ last push).</summary>
        InSync,
        /// <summary>Server file is newer than last push (someone else pushed).</summary>
        ServerAhead,
        /// <summary>Local has been modified since last push.</summary>
        LocalAhead,
        /// <summary>Both local and server have changed since last push.</summary>
        Conflicted,
        /// <summary>Server file doesn't exist.</summary>
        ServerMissing,
    }
}
