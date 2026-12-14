using System;
using System.Collections.Generic;

namespace Finn.Model;

/// <summary>Portable index for a shared group and its independently stored projects.</summary>
public sealed class SharedGroupManifest
{
    public int Version { get; set; } = 1;
    public Guid GroupId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "Project";
    public List<SharedGroupEntry> Groups { get; set; } = [];
    public List<SharedGroupProjectEntry> Projects { get; set; } = [];
}

public sealed class SharedGroupEntry
{
    public Guid Id { get; set; }
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "Project";
    public int SortOrder { get; set; }
    public string ColorTag { get; set; } = string.Empty;
}

public sealed class SharedGroupProjectEntry
{
    public Guid ProjectId { get; set; }
    public Guid GroupId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
}
