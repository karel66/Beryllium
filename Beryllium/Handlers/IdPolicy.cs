using System.Globalization;

using Beryllium.API;

using Novell.Directory.Ldap;

namespace Beryllium.Handlers
{
    /// <summary>
    /// An ID policy as its entry holds it (class <c>berylliumIdPolicy</c>, schema/id-policy-schema.ldif, whose attributes
    /// mean the same as those of NetIQ's ID Provider driver), and the arithmetic on it: which number is next, and how it is written. It issues nothing itself, <see cref="IdGenerator"/> does.
    /// </summary>
    internal sealed class IdPolicy
    {
        public const string LastIdAttribute = "beryl-idPolLastID";
        public const string MinAttribute = "beryl-idPolMin";
        public const string MaxAttribute = "beryl-idPolMax";
        public const string PrefixAttribute = "beryl-idPolPrefix";
        public const string FillAttribute = "beryl-idPolFill";
        public const string AreaAttribute = "beryl-idPolArea";
        public const string AreaIncludesAttribute = "beryl-idPolAreaEI";

        /// <summary>What a policy is read with.</summary>
        public static readonly string[] Attributes =
            [LastIdAttribute, MinAttribute, MaxAttribute, PrefixAttribute, FillAttribute, AreaAttribute, AreaIncludesAttribute];

        private readonly long _min;
        private readonly long _max;
        private readonly long? _last;
        private readonly string _prefix;
        private readonly bool _fill;
        private readonly bool _onlyArea;
        private readonly List<(long From, long To)> _area;

        private IdPolicy(string name, Dictionary<string, string> values)
        {
            this.LastId = values.GetValueOrDefault(LastIdAttribute);
            this._last = this.LastId is null ? null : Number(name, LastIdAttribute, this.LastId);
            this._min = Required(name, MinAttribute, values);
            this._max = Required(name, MaxAttribute, values);
            if (this._min > this._max)
            {
                throw new IdPolicyException($"ID policy {name}: {MinAttribute} {this._min} is above {MaxAttribute} {this._max}.");
            }
            this._prefix = values.GetValueOrDefault(PrefixAttribute, "");
            this._fill = IsTrue(values, FillAttribute);
            this._area = Area(name, values.GetValueOrDefault(AreaAttribute, ""));
            this._onlyArea = this._area.Count > 0 && IsTrue(values, AreaIncludesAttribute);
        }

        /// <summary>The last ID exactly as stored, which is the value an update has to delete; null when none was issued yet.</summary>
        public string? LastId { get; }

        /// <summary>The policy <paramref name="name"/> from its <paramref name="entry"/>.</summary>
        /// <exception cref="IdPolicyException">It has no range, or a value that makes no sense.</exception>
        public static IdPolicy Read(string name, LdapEntry entry)
        {
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (LdapAttribute attribute in entry.GetAttributeSet().Values)
            {
                if (attribute.Size() > 0)
                {
                    values[attribute.Name] = attribute.StringValue;
                }
            }
            return new IdPolicy(name, values);
        }

        /// <summary>
        /// The number to issue next, or null when the range is used up. The minimum counts also after the first ID, so an
        /// administrator can raise it to skip numbers.
        /// </summary>
        public long? Next()
        {
            long next = this._last is { } last ? Math.Max(this._min, last + 1) : this._min;
            // The ranges are in order of their start, so one pass is enough. A range can span two billion numbers, so
            // they are stepped over as a whole.
            bool allowed = !this._onlyArea;
            foreach ((long from, long to) in this._area)
            {
                if (to < next)
                {
                    continue;
                }
                if (this._onlyArea)
                {
                    next = Math.Max(next, from);
                    allowed = true;
                    break;
                }
                if (from > next)
                {
                    break;
                }
                next = to + 1;
            }
            return allowed && next <= this._max ? next : null;
        }

        /// <summary>The ID as it is issued: the prefix, then the number, with leading zeros to the length of the maximum if the policy fills.</summary>
        public string Format(long id)
        {
            string number = id.ToString(CultureInfo.InvariantCulture);
            return this._prefix + (this._fill ? number.PadLeft(this._max.ToString(CultureInfo.InvariantCulture).Length, '0') : number);
        }

        private static bool IsTrue(Dictionary<string, string> values, string attribute) =>
            string.Equals(values.GetValueOrDefault(attribute), "TRUE", StringComparison.OrdinalIgnoreCase);

        private static long Required(string name, string attribute, Dictionary<string, string> values) =>
            values.TryGetValue(attribute, out string? value)
                ? Number(name, attribute, value)
                : throw new IdPolicyException($"ID policy {name} has no {attribute}, or the WriterAccount has no right to read it.");

        /// <summary>A number from 0 to 2147483647, the range NetIQ allows; a long, so that one more is still a number.</summary>
        private static long Number(string name, string attribute, string value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                ? number
                : throw new IdPolicyException($"ID policy {name}: {attribute} \"{value}\" is not a number from 0 to {int.MaxValue}.");

        /// <summary>Numbers and ranges, as in <c>10,100,5000-10000</c>, in order of their start.</summary>
        private static List<(long From, long To)> Area(string name, string list)
        {
            List<(long From, long To)> area = [];
            foreach (string part in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                string[] ends = part.Split('-', StringSplitOptions.TrimEntries);
                long from = Number(name, AreaAttribute, ends[0]);
                long to = ends.Length == 1 ? from : Number(name, AreaAttribute, ends[1]);
                if (ends.Length > 2 || to < from)
                {
                    throw new IdPolicyException($"ID policy {name}: {AreaAttribute} \"{part}\" is not a number or a range such as 5000-10000.");
                }
                area.Add((from, to));
            }
            area.Sort();
            return area;
        }
    }
}