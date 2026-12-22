namespace Beryllium.API
{
    /// <summary>What happened to an attribute's value.</summary>
    public enum AttributeChangeKind
    {
        /// <summary>A value was added.</summary>
        Added,

        /// <summary>A value was removed; with no value, the whole attribute was removed.</summary>
        Removed,
    }
}