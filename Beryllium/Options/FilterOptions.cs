using Beryllium.Ldap;

namespace Beryllium.Options
{
    /// <summary>
    /// Which entries and attributes a driver reports on (section <c>Filter</c> of an entry in Beryllium:Drivers).
    /// </summary>
    public sealed class FilterOptions
    {
        /// <summary>The top of the subtree to report on, an LDAP DN (see also <see cref="Scope"/>). Required.</summary>
        public string BaseDn { get; set; } = "";

        /// <summary>How far below <see cref="BaseDn"/> the entries may be.</summary>
        public SearchScope Scope { get; set; } = SearchScope.Subtree;

        /// <summary>
        /// Object classes to report on, as the event names the entry's class: one LDAP class name, its own structural class
        /// (<c>inetOrgPerson</c>), never a superclass, so <c>Person</c> does not match an inetOrgPerson. Compared ignoring
        /// case. Empty = every class. eDirectory's ChangePassword event names no class, so a driver with classes reports no
        /// password changes. The first events of a new entry name none either; they wait for one that does
        /// (<see cref="Beryllium.Monitoring.UnnamedClassHold"/>).
        /// </summary>
        public List<string> ObjectClass { get; set; } = [];

        /// <summary>Attributes to monitor. Empty = all user attributes.</summary>
        public List<string> Attributes { get; set; } = [];

        /// <summary>What cannot be used, by setting. That there is a base DN is checked for all drivers together.</summary>
        internal IEnumerable<(string Setting, string Text)> Problems()
        {
            if (!string.IsNullOrWhiteSpace(this.BaseDn) && !DN.LooksLikeLdapDn(this.BaseDn))
            {
                yield return (nameof(this.BaseDn), $"\"{this.BaseDn}\" is not an LDAP DN (ou=unit,o=org).");
            }
            if (!Enum.IsDefined(this.Scope))
            {
                yield return (nameof(this.Scope), $"{this.Scope} is not one of {string.Join(", ", Enum.GetNames<SearchScope>())}.");
            }
            if (this.Attributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a))
            {
                yield return (nameof(this.Attributes), "names must not be blank or begin or end with spaces; such a name matches no attribute.");
            }
            if (this.ObjectClass.Any(static c => string.IsNullOrWhiteSpace(c) || c.Trim() != c))
            {
                yield return (nameof(this.ObjectClass), "names must not be blank or begin or end with spaces; such a name matches no entry.");
            }
        }
    }
}