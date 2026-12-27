namespace Beryllium.Options
{
    /// <summary>
    /// Which entries and attributes a driver reports on (section <c>Filter</c> of an entry in Beryllium:Drivers).
    /// <see cref="DriverOptions.Problems"/> checks it.
    /// </summary>
    public sealed class FilterOptions
    {
        /// <summary>The top of the subtree to report on, an LDAP DN (see also <see cref="DriverOptions.Scope"/>). Required.</summary>
        public string BaseDn { get; set; } = "";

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
    }
}