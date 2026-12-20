namespace Beryllium.Options
{
    public static class SearchScopeExtensions
    {
        /// <summary>Novell.Directory.Ldap scope constant.</summary>
        public static int ToLdapScope(this SearchScope scope) => scope switch
        {
            SearchScope.Base => Novell.Directory.Ldap.LdapConnection.ScopeBase,
            SearchScope.OneLevel => Novell.Directory.Ldap.LdapConnection.ScopeOne,
            _ => Novell.Directory.Ldap.LdapConnection.ScopeSub,
        };
    }
}