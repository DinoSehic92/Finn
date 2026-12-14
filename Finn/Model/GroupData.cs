using System;
using System.Text.Json.Serialization;

namespace Finn.Model
{
    /// <summary>
    /// Represents a named project group (or subgroup) in the tree view.
    /// Projects reference a group by <see cref="Name"/> via <see cref="ProjectData.Parent"/>.
    /// </summary>
    public class GroupData
    {
        /// <summary>Stable identity used by shared-group manifests.</summary>
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>Display name. Also the key referenced by <see cref="ProjectData.Parent"/>.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Path to the shared-group manifest. Set only on the shared root group.</summary>
        public string? SharedPath { get; set; }

        /// <summary>SHA-256 revision of the last group manifest synchronized locally.</summary>
        public string? LastSyncedRevision { get; set; }

        /// <summary>True when this machine created the shared group.</summary>
        public bool IsOriginalOwner { get; set; }

        /// <summary>True when this group is linked to a shared manifest.</summary>
        [JsonIgnore]
        public bool IsShared => !string.IsNullOrWhiteSpace(SharedPath);

        /// <summary>
        /// Name of the parent group, or null/empty for a top-level group.
        /// Only one level of nesting is supported (group → subgroup → projects).
        /// </summary>
        public string? ParentGroup { get; set; }

        /// <summary>Category this group belongs to ("Project", "Archive", "Library").</summary>
        public string Category { get; set; } = "Project";

        /// <summary>Controls display order within the same level.</summary>
        public int SortOrder { get; set; }

        /// <summary>Color tag name (e.g. "Blue", "Green") matching the file/project tag palette. Empty = no color.</summary>
        public string ColorTag { get; set; } = string.Empty;
    }
}
