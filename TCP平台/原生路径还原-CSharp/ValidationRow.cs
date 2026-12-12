internal sealed record ValidationRow(string Category, string Status, string Code, string Title,
    string Detail, string? ResourceId = null, string? ResourceName = null, string? Family = null,
    string? NodeId = null);
