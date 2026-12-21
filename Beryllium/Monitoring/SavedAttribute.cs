using Beryllium.API;

namespace Beryllium.Monitoring
{
    /// <summary>An attribute of a saved add, or (with <see cref="Kind"/>) a modification of a saved modify.</summary>
    internal sealed record SavedAttribute(string Name, List<byte[]> Values, ModificationKind? Kind = null);
}