namespace Beryllium.Options
{
    /// <summary>
    /// An account to bind with (config: <c>"Credentials": { "User": "&lt;dn&gt;", "Password": "&lt;protected password&gt;" }</c>).
    /// <see cref="Password"/> is never the password itself but its form encrypted for a certificate, made with
    /// <c>Beryllium.exe --protect</c> (see <see cref="ProtectedPassword"/>).
    /// </summary>
    public sealed class Credentials
    {
        /// <summary>The account's full LDAP DN.</summary>
        public string? User { get; set; }

        /// <summary>The password, encrypted for a certificate by <c>Beryllium.exe --protect</c> (<c>cms:</c> + base64).</summary>
        public string? Password { get; set; }

        /// <summary>The DN to bind with, without whitespace around it, or null when no user is set.</summary>
        public string? Dn => string.IsNullOrWhiteSpace(this.User) ? null : Ldap.DN.Trim(this.User);

        /// <summary>
        /// Configuration errors: a user without a password (unless <paramref name="passwordRequired"/> is false) or a
        /// password without a user, a user that is not an LDAP DN, or a password that this account cannot decrypt.
        /// <paramref name="path"/> is the config path of this section.
        /// </summary>
        public IEnumerable<string> Problems(string path, string? describedAs = null, bool passwordRequired = true)
        {
            string at = describedAs is null ? path : $"{path} ({describedAs})";
            bool hasUser = this.Dn is not null;
            bool hasPassword = !string.IsNullOrWhiteSpace(this.Password);
            if (hasUser && !hasPassword && passwordRequired)
            {
                yield return $"{at} has a User but no Password. Run Beryllium.exe --protect and put its output in " +
                             $"{path}:Password (or {path.Replace(":", "__")}__Password).";
            }

            if (hasPassword && !hasUser)
            {
                yield return $"{at} has a Password but no User.";
            }

            if (hasUser && !Ldap.DN.LooksLikeLdapDn(this.Dn!))
            {
                yield return $"{at}: User \"{this.Dn}\" is not an LDAP DN (cn=name,ou=unit,o=org).";
            }

            if (hasPassword && ProtectedPassword.Problem(this.Password!) is { } passwordProblem)
            {
                yield return $"{at}: Password cannot be decrypted: {passwordProblem}";
            }
        }

        /// <summary>Never shows the password.</summary>
        public override string ToString() => this.User ?? "";
    }
}