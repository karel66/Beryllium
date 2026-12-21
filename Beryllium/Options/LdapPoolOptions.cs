using Beryllium.Ldap;

namespace Beryllium.Options
{
    /// <summary>
    /// The LDAP connections Beryllium keeps for the WriterAccount to write back with (section <c>Beryllium:Pool</c>, see
    /// <see cref="LdapConnectionPool"/>). Binding takes a TLS handshake and a bind per connection, so connections are
    /// reused across events instead of being opened and closed for every change written back.
    /// </summary>
    public sealed class LdapPoolOptions
    {
        /// <summary>Most connections the pool opens. It opens as many as all filters have workers together, up to this.</summary>
        public int MaxConnections { get; set; } = 8;

        /// <summary>Largest <see cref="MaxConnections"/>.</summary>
        public const int MaxMaxConnections = 64;

        /// <summary>
        /// A connection that has been idle this long is checked with a root DSE read before it is used again, because
        /// eDirectory, firewalls and load balancers drop idle connections without telling the client. 0 = check every time.
        /// </summary>
        public int ValidateAfterSeconds { get; set; } = 60;

        /// <summary>A connection idle this long is closed; the next write-back opens a new one.</summary>
        public int IdleTimeoutSeconds { get; set; } = 300;

        /// <summary>
        /// Longest wait for eDirectory to answer one write-back operation. A server that takes the request and never
        /// answers, or a connection dropped without a word, would otherwise hold the entry's worker and the pooled
        /// connection forever; after this long the connection is closed and the operation tried again on a new one. Opening
        /// a connection (TLS handshake and bind) may take <see cref="BerylliumOptions.ConnectTimeoutSeconds"/> plus this.
        /// </summary>
        public int OperationTimeoutSeconds { get; set; } = 30;

        /// <summary>
        /// After eDirectory refuses an account's bind (wrong or expired password, account locked), write-back does not try
        /// that bind again for this long, so failed binds from every worker cannot trip intruder detection and lock the
        /// account. Until a bind has worked, binds go one at a time for the same reason. 0 = try on the next write-back.
        /// </summary>
        public int BindPauseSeconds { get; set; } = 300;

        /// <summary>Why the settings cannot be used; empty when they can.</summary>
        public IEnumerable<string> Problems()
        {
            if (this.MaxConnections is < 1 or > MaxMaxConnections)
            {
                yield return $"MaxConnections {this.MaxConnections} is not between 1 and {MaxMaxConnections}.";
            }
            if (this.ValidateAfterSeconds is < 0 or > 86_400)
            {
                yield return $"ValidateAfterSeconds {this.ValidateAfterSeconds} is not between 0 and 86400.";
            }
            if (this.IdleTimeoutSeconds is < 1 or > 86_400)
            {
                yield return $"IdleTimeoutSeconds {this.IdleTimeoutSeconds} is not between 1 and 86400.";
            }
            if (this.OperationTimeoutSeconds is < 1 or > 3_600)
            {
                yield return $"OperationTimeoutSeconds {this.OperationTimeoutSeconds} is not between 1 and 3600.";
            }
            if (this.BindPauseSeconds is < 0 or > 86_400)
            {
                yield return $"BindPauseSeconds {this.BindPauseSeconds} is not between 0 and 86400.";
            }
        }
    }
}