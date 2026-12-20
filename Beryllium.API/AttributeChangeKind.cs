namespace Beryllium.API
{
    public enum AttributeChangeKind
    {
        /// <summary>A value was added.</summary>
        Added,

        /// <summary>A value was removed; with no value, the whole attribute was removed.</summary>
        Removed,
    }
}