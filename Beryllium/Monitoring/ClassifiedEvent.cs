using Beryllium.API;

namespace Beryllium.Monitoring
{
    /// <summary>What one eDirectory event means as a directory change, before it is matched to the filters.</summary>
    /// <param name="Attribute">For value events: the attribute and the value added or removed.</param>
    public sealed record ClassifiedEvent(DirectoryChangeType ChangeType, string Dn, string? PreviousDn, AttributeChange? Attribute);
}