namespace Beryllium.API
{
    /// <summary>One attribute value added or removed, as carried by the eDirectory event.</summary>
    public sealed record AttributeChange(
        string Attribute,
        AttributeChangeKind Kind,
        IReadOnlyList<string> AddedValues,
        IReadOnlyList<string> RemovedValues);
}