using System.Globalization;
using System.Text;

using Beryllium.API;

namespace Beryllium.Logging
{
    /// <summary>
    /// The attribute changes of an event as the log shows them: long values are cut, and what could be mistaken for a log
    /// line of its own is escaped.
    /// </summary>
    internal static class AttributeChangeText
    {
        private const int MaxValueLength = 200;

        /// <summary>The changes as they follow the DN in the log line, each after a space; empty when there are none.</summary>
        public static string Describe(IReadOnlyList<AttributeChange> changes)
        {
            StringBuilder details = new();
            foreach (AttributeChange attr in changes)
            {
                _ = details.Append(' ').Append(attr.Attribute).Append(' ').Append(attr.Kind);
                if (attr.AddedValues.Count > 0)
                {
                    _ = details.Append(" +").Append(Join(attr.AddedValues));
                }
                if (attr.RemovedValues.Count > 0)
                {
                    _ = details.Append(" -").Append(Join(attr.RemovedValues));
                }
                if (attr.Kind == AttributeChangeKind.Removed && attr.RemovedValues.Count == 0)
                {
                    _ = details.Append(" (all values)");
                }
            }
            return details.ToString();
        }

        private static string Join(IReadOnlyList<string> values) =>
            "[" + string.Join(", ", values.Select(static v => ForLog(v.Length > MaxValueLength ? v[..MaxValueLength] + "…" : v))) + "]";

        /// <summary>
        /// A value as it goes into a log line: anyone who can change an attribute in a filter's scope chooses its value, and
        /// the log writes message text as it is, so a line break in a value would start a line that looks like the
        /// service's own. CR and LF become <c>\r</c> and <c>\n</c>, other line breaks and control characters (but tab)
        /// <c>\uXXXX</c>, and a backslash is doubled, so the escapes cannot be mistaken for the value's own text.
        /// </summary>
        internal static string ForLog(string value)
        {
            if (!value.Any(static c => c == '\\' || NeedsEscape(c)))
            {
                return value;
            }

            StringBuilder text = new(value.Length + 8);
            foreach (char c in value)
            {
                _ = c switch
                {
                    '\\' => text.Append(@"\\"),
                    '\r' => text.Append(@"\r"),
                    '\n' => text.Append(@"\n"),
                    _ when NeedsEscape(c) => text.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)),
                    _ => text.Append(c),
                };
            }
            return text.ToString();
        }

        private static bool NeedsEscape(char c) => (char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029';
    }
}