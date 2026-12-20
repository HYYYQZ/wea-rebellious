namespace Wea.App;

// Product DTOs live in AppInventorySource.cs. This focused console project links
// the coordinator and protocol without pulling in WPF or the ADB shell adapter.
public sealed class AppMetadata
{
    public string Label;
    public byte[] IconPng;
    public bool? IsSystem;
    public bool? HasLauncher;
}

public sealed record AppCatalog(IReadOnlyList<string> Packages, IDictionary<string, AppMetadata> Metadata);
