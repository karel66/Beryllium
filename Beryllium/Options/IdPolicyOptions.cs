using Beryllium.Ldap;

namespace Beryllium.Options
{
    /// <summary>Where the policies are that handlers get IDs from (section <c>Beryllium:IdPolicies</c>).</summary>
    public sealed class IdPolicyOptions
    {
        /// <summary>
        /// The DN of the entry the ID policies are directly under. The policy <c>wfid</c> is <c>cn=wfid</c> there. Used
        /// only when a filter's handler takes <see cref="API.IIdGenerator"/>.
        /// </summary>
        public string ContainerDn { get; set; } = "o=Beryllium";

        /// <summary>Why the settings cannot be used; empty when they can. A blank container is an error only for a filter whose handler needs it.</summary>
        public IEnumerable<string> Problems()
        {
            if (!string.IsNullOrWhiteSpace(this.ContainerDn) && !DN.LooksLikeLdapDn(this.ContainerDn))
            {
                yield return $"ContainerDn \"{this.ContainerDn}\" is not an LDAP DN (o=Beryllium).";
            }
        }
    }
}