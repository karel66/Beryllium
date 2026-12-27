namespace Beryllium.API
{
    /// <summary>Takes a DN apart, for the DN an entry has after a rename or move.</summary>
    internal static class DnParts
    {
        /// <summary>
        /// The first RDN of <paramref name="dn"/> and the DN of its parent, null when it has none. A <c>,</c> escaped by a
        /// <c>\</c> is part of a name, and so is an escaped space at its end.
        /// </summary>
        public static (string Rdn, string? Parent) Split(string dn)
        {
            bool escaped = false;
            for (int i = 0; i < dn.Length; i++)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (dn[i] == '\\')
                {
                    escaped = true;
                }
                else if (dn[i] == ',')
                {
                    return (Trim(dn[..i]), Trim(dn[(i + 1)..]));
                }
            }
            return (Trim(dn), null);
        }

        private static string Trim(string part)
        {
            string trimmed = part.Trim(' ');
            int backslashes = trimmed.Length - trimmed.TrimEnd('\\').Length;
            return (backslashes & 1) != 0 && part.EndsWith(' ') ? trimmed + ' ' : trimmed; // the last one escapes a space that was cut off
        }
    }
}