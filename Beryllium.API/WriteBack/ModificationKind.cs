namespace Beryllium.API
{
    /// <summary>What a modification does to an attribute.</summary>
    public enum ModificationKind
    {
        /// <summary>Adds the values to the attribute.</summary>
        Add,

        /// <summary>Removes the values, or the whole attribute when there are none.</summary>
        Delete,

        /// <summary>Replaces all values with the given ones. With no values it removes the attribute.</summary>
        Replace,
    }
}