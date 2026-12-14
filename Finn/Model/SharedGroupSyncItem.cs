using System;
using System.Collections.Generic;

namespace Finn.Model;

/// <summary>One project row shown while reviewing a group-wide push or pull.</summary>
public sealed class SharedGroupSyncItem
{
    public Guid ProjectId { get; set; }
    public string ProjectName { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public List<SharedDiffEntry> DiffEntries { get; set; } = [];
    public bool IsSelected { get; set; } = true;
    public bool CanSelect { get; set; } = true;
    public string FilePath { get; set; } = string.Empty;
    public string ExpectedServerRevision { get; set; } = string.Empty;
    public ProjectData? LocalProject { get; set; }
    public ProjectData? ServerProject { get; set; }
}
