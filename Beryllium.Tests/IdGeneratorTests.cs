using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>The generator handlers can take: every ID once, whatever happens to the update, and its errors.</summary>
    public sealed class IdGeneratorTests : IDisposable
    {
        private const string Wfid = "cn=wfid,o=Beryllium";
        private const string LastId = "beryl-idPolLastID";

        private readonly FakeLdap _directory = new();
        private readonly BerylliumOptions _options = new()
        {
            WriterAccount = new Credentials { User = "cn=a1,ou=accounts,o=sys", Password = "cms:pw" },
            Drivers = [new DriverOptions { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class, Workers = 8 }],
        };

        private readonly LdapConnectionPool _pool;
        private readonly RecordingLogger<IdGenerator> _log = new();
        private readonly IdGenerator _ids;

        public IdGeneratorTests()
        {
            this._pool = new LdapConnectionPool(this._options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance);
            this._ids = new IdGenerator(this._pool, this._options, this._log);
            this._directory.SingleValued.Add(LastId);
            this._directory.SetValues(Wfid, "beryl-idPolMin", "10000000");
            this._directory.SetValues(Wfid, "beryl-idPolMax", "99999999");
            this._directory.SetValues(Wfid, "beryl-idPolPrefix", "WFID");
            this._directory.SetValues(Wfid, LastId, "10000000");
        }

        public void Dispose() => this._pool.Dispose();

        private Task<string> Next(string policy = "wfid") => this._ids.NextIdAsync(policy, TestContext.Current.CancellationToken);

        private string Last => Assert.Single(this._directory.ValuesOf(Wfid, LastId));

        /// <summary>Another caller records <paramref name="id"/> between this one's read and its update.</summary>
        private void AnotherCallerRecords(string id)
        {
            bool done = false;
            this._directory.Script = operation =>
            {
                if (!done && operation.Contains($" add:{LastId}", StringComparison.Ordinal))
                {
                    done = true;
                    this._directory.SetValues(Wfid, LastId, id);
                }
                return (null, false);
            };
        }

        [Fact]
        public async Task The_next_id_is_recorded_before_it_is_returned()
        {
            Assert.Equal("WFID10000001", await Next());

            Assert.Equal("10000001", this.Last);
            Assert.Equal([$"modify {Wfid} delete:{LastId}[1] add:{LastId}[1]"], this._directory.Applied);
        }

        [Fact]
        public async Task The_first_id_of_a_policy_is_its_minimum()
        {
            this._directory.Values[DN.Normalize(Wfid)].Remove(LastId);

            Assert.Equal("WFID10000000", await Next());

            Assert.Equal([$"modify {Wfid} add:{LastId}[1]"], this._directory.Applied);
        }

        [Fact]
        public async Task When_another_caller_was_first_the_number_after_its_own_is_taken()
        {
            AnotherCallerRecords("10000001");

            Assert.Equal("WFID10000002", await Next());
        }

        [Theory]
        [InlineData("10000000", "WFID10000001")] // the add is refused as the same value
        [InlineData("10000004", "WFID10000005")] // or as a second value
        public async Task Two_first_callers_do_not_get_the_same_id(string recorded, string next)
        {
            this._directory.Values[DN.Normalize(Wfid)].Remove(LastId);
            AnotherCallerRecords(recorded);

            Assert.Equal(next, await Next());
        }

        [Fact]
        public async Task A_lost_answer_skips_a_number_rather_than_issue_it_twice()
        {
            this._directory.FailOnce($"modify {Wfid} delete:{LastId}[1] add:", LdapException.LdapTimeout, afterApply: true);

            Assert.Equal("WFID10000002", await Next());

            Assert.Equal("10000002", this.Last);
        }

        [Fact]
        public async Task A_server_that_takes_a_stale_update_for_done_issues_no_ids()
        {
            this._directory.PermissiveModify = true;

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => Next());

            Assert.Contains("ldapPermissiveModify", ex.Message);
            Assert.Equal("10000000", this.Last);

            this._directory.PermissiveModify = false; // once it is turned off, the change that waited gets its ID
            Assert.Equal("WFID10000001", await Next());
        }

        [Fact]
        public async Task Another_refusal_does_not_prove_that_stale_updates_are_refused()
        {
            this._directory.PermissiveModify = true;
            this._directory.FailOnce($"modify {Wfid} delete:{LastId}[1]", LdapException.ConstraintViolation, afterApply: false);

            await Assert.ThrowsAsync<IdPolicyException>(() => Next());

            await Assert.ThrowsAsync<TransientHandlerException>(() => Next()); // checked again, not taken for proven
            Assert.Equal("10000000", this.Last);
        }

        [Fact]
        public async Task An_id_lost_to_others_every_time_is_tried_again_later_without_holding_a_connection()
        {
            int last = 10000000, waits = 0;
            this._directory.Script = operation =>
            {
                if (operation.Contains($" add:{LastId}", StringComparison.Ordinal))
                {
                    this._directory.SetValues(Wfid, LastId, $"{++last}");
                }
                return (null, false);
            };
            this._ids.Delay = async (_, ct) =>
            {
                waits++;
                // All of the pool's connections can be in use at once: the caller that waits holds none.
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                using Barrier all = new(this._options.Pool.MaxConnections);
                await Task.WhenAll(Enumerable.Range(0, all.ParticipantCount).Select(_ => Task.Factory.StartNew(
                    () => this._pool.ExecuteAsync((_, inner) => { all.SignalAndWait(inner); return Task.CompletedTask; }, limit.Token),
                    limit.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));
            };

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => Next());

            Assert.Contains("wfid", ex.Message);
            Assert.Equal(IdGenerator.MaxAttempts, last - 10000000);
            Assert.Equal(IdGenerator.MaxAttempts - 1, waits);
        }

        [Fact]
        public async Task Spaces_around_the_container_are_ignored()
        {
            this._options.IdPolicies.ContainerDn = "  o=Beryllium ";

            Assert.Equal("WFID10000001", await Next());

            Assert.Equal([$"modify {Wfid} delete:{LastId}[1] add:{LastId}[1]"], this._directory.Applied);
        }

        [Fact]
        public async Task A_last_id_the_account_cannot_read_is_an_error_not_a_new_start()
        {
            this._directory.Unreadable.Add(LastId);

            IdPolicyException ex = await Assert.ThrowsAsync<IdPolicyException>(() => Next());

            Assert.Contains(LastId, ex.Message);
            Assert.Equal("10000000", this.Last);
        }

        [Fact]
        public async Task Ids_asked_for_at_once_are_all_different()
        {
            string[] ids = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => Next())));

            Assert.Equal(Enumerable.Range(10000001, 50).Select(static n => $"WFID{n}"), ids.Order(StringComparer.Ordinal));
            Assert.Equal("10000050", this.Last);
        }

        [Fact]
        public async Task A_used_up_range_waits_for_an_administrator()
        {
            this._directory.SetValues(Wfid, LastId, "99999999");

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => Next());

            Assert.Contains("wfid", ex.Message);
            Assert.Empty(this._directory.Applied);
            Assert.False(Assert.Single(this._directory.Opened).Disposed); // no reason to close the connection
        }

        [Theory]
        [InlineData(LdapException.ServerDown)]
        [InlineData(LdapException.InvalidCredentials)]
        public async Task An_unreachable_directory_or_refused_bind_is_tried_again_later(int resultCode)
        {
            this._directory.ConnectError = FakeLdap.Error(resultCode);

            await Assert.ThrowsAsync<TransientHandlerException>(() => Next());
        }

        [Fact]
        public async Task A_missing_policy_is_an_error()
        {
            IdPolicyException ex = await Assert.ThrowsAsync<IdPolicyException>(() => Next("nope"));

            Assert.Contains("cn=nope,o=Beryllium", ex.Message);
        }

        [Fact]
        public async Task A_policy_with_unusable_values_is_an_error_and_the_connection_is_kept()
        {
            this._directory.SetValues(Wfid, "beryl-idPolMin", "x");

            await Assert.ThrowsAsync<IdPolicyException>(() => Next());

            Assert.False(Assert.Single(this._directory.Opened).Disposed);
        }

        [Theory]
        [InlineData("read ")]
        [InlineData("modify ")]
        public async Task Missing_rights_are_an_error(string operation)
        {
            this._directory.FailOnce(operation, LdapException.InsufficientAccessRights, afterApply: false);

            IdPolicyException ex = await Assert.ThrowsAsync<IdPolicyException>(() => Next());

            Assert.Contains("50", ex.Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData(" x")]
        [InlineData("x ")]
        [InlineData("x,ou=other")]
        [InlineData("x+y=z")]
        [InlineData("x\\2c")]
        [InlineData("#78")]
        [InlineData("x\r\ny")]
        [InlineData("x\u007f")]
        public async Task A_policy_name_cannot_change_the_dn(string policy)
        {
            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => Next(policy));

            Assert.False(ex.Message.Any(char.IsControl), "a line break in a name from data would start a line of its own in the log");

            Assert.Equal(0, this._directory.Connects);
        }

        [Fact]
        public async Task A_stop_is_not_taken_for_an_error_of_the_directory()
        {
            using CancellationTokenSource stop = new();
            await stop.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this._ids.NextIdAsync("wfid", stop.Token));
        }

        [Fact]
        public async Task The_log_does_not_hold_the_id()
        {
            AnotherCallerRecords("10000001");

            await Next();

            Assert.NotEmpty(this._log.Lines);
            Assert.DoesNotContain(this._log.Lines, static l => l.Message.Contains("1000000", StringComparison.Ordinal));
        }

        [Fact]
        public void The_service_gives_a_handler_that_takes_the_generator_its_generator()
        {
            ServiceCollection services = new();
            new Startup(new ConfigurationBuilder().Build(), new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
                .ConfigureBeryllium(services);
            using ServiceProvider service = services.BuildServiceProvider();
            Assert.Null(HandlerConstructor.Problem(typeof(WithGenerator), service.GetRequiredService<IServiceProviderIsService>()));

            ServiceCollection fake = new();
            fake.AddSingleton<IIdGenerator>(this._ids);
            using ServiceProvider provider = fake.BuildServiceProvider();
            IConfigurationSection section = new ConfigurationBuilder().Build().GetSection("Beryllium:Drivers:0");

            WithGenerator handler = Assert.IsType<WithGenerator>(HandlerConstructor.Create(typeof(WithGenerator), provider, new ConfigurationBuilder().Build(), section));

            Assert.Same(this._ids, handler.Ids);
        }

        [Fact]
        public void A_handler_that_takes_the_generator_needs_the_container_and_a_writer_account()
        {
            ServiceCollection services = new();
            services.AddSingleton<IIdGenerator>(this._ids);
            using ServiceProvider provider = services.BuildServiceProvider();
            IServiceProviderIsService registered = provider.GetRequiredService<IServiceProviderIsService>();

            foreach (Type type in new[] { typeof(WithGenerator), typeof(MaybeGenerator) })
            {
                string? problem = HandlerConstructor.Problem(type, registered, canIssueIds: false);
                Assert.Contains("Beryllium:IdPolicies:ContainerDn", problem);
                Assert.Contains("Beryllium:WriterAccount", problem);
                Assert.Null(HandlerConstructor.Problem(type, registered, canIssueIds: true));
            }
            Assert.Null(HandlerConstructor.Problem(typeof(HandlerConstructorTests.WithSection), registered, canIssueIds: false));
        }

        [Fact]
        public void Ids_can_be_issued_with_a_container_and_a_password()
        {
            Assert.True(this._options.CanIssueIds); // the container has a default

            this._options.IdPolicies.ContainerDn = " ";
            Assert.False(this._options.CanIssueIds);

            this._options.IdPolicies.ContainerDn = "o=Beryllium";
            this._options.WriterAccount!.Password = null;
            Assert.False(this._options.CanIssueIds);
        }

        public sealed class WithGenerator(IIdGenerator ids) : HandlerConstructorTests.Handler
        {
            public IIdGenerator Ids => ids;
        }

        public sealed class MaybeGenerator(IIdGenerator? ids = null) : HandlerConstructorTests.Handler
        {
            public IIdGenerator? Ids => ids;
        }
    }
}