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
    /// <summary>The reader handlers can take: what it returns, what it never returns, its errors, and when startup refuses it.</summary>
    public sealed class DirectoryReaderTests : IDisposable
    {
        private const string Jane = "cn=jane,ou=users,o=org";

        private readonly FakeLdap _directory = new();
        private readonly BerylliumOptions _options = new()
        {
            WriterAccount = new Credentials { User = "cn=a1,ou=accounts,o=sys", Password = "cms:pw" },
            Drivers = [new DriverOptions { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class }],
        };

        private readonly LdapConnectionPool _pool;
        private readonly DirectoryReader _reader;

        public DirectoryReaderTests()
        {
            this._pool = new LdapConnectionPool(this._options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance);
            this._reader = new DirectoryReader(this._pool, this._options);
            this._directory.SetValues(Jane, "mail", "jane@xiam.local");
            this._directory.SetValues(Jane, "uid", "jane");
            this._directory.SetValues(Jane, "member", "cn=a,o=org", "cn=b,o=org");
        }

        public void Dispose() => this._pool.Dispose();

        [Fact]
        public async Task A_read_returns_the_attributes_asked_for_and_null_for_a_missing_entry()
        {
            DirectoryEntry? entry = await this._reader.ReadEntryAsync(Jane, ["MAIL", "member"], TestContext.Current.CancellationToken);

            Assert.NotNull(entry);
            Assert.Equal(Jane, entry.Dn);
            Assert.Equal("jane@xiam.local", entry.GetString("mail"));
            Assert.Equal(["cn=a,o=org", "cn=b,o=org"], entry.GetStrings("Member"));
            Assert.False(entry.Has("uid"));
            Assert.Empty(entry.GetStrings("uid"));
            Assert.Null(await this._reader.ReadEntryAsync("cn=gone,ou=users,o=org", null, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Password_values_are_never_returned_even_when_named_or_read_with_all_attributes()
        {
            this._directory.SetValues(Jane, "userPassword;binary", "secret");
            this._directory.SetValues(Jane, "userPassword", "secret");

            DirectoryEntry all = (await this._reader.ReadEntryAsync(Jane, null, TestContext.Current.CancellationToken))!;
            DirectoryEntry named = (await this._reader.ReadEntryAsync(Jane, ["userPassword", "mail"], TestContext.Current.CancellationToken))!;
            DirectoryEntry only = (await this._reader.ReadEntryAsync(Jane, ["userpassword;binary"], TestContext.Current.CancellationToken))!;

            Assert.Equal("jane", all.GetString("uid"));
            Assert.DoesNotContain(all.Attributes.Keys, static k => k.StartsWith("userPassword", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(["mail"], named.Attributes.Keys);
            Assert.Empty(only.Attributes);
            Assert.Equal(Jane, only.Dn);
        }

        [Fact]
        public async Task A_server_outage_is_a_transient_error_so_the_change_is_tried_again()
        {
            this._directory.Script = static op => (op.StartsWith("read ", StringComparison.Ordinal) ? FakeLdap.Error(LdapException.ServerDown) : null, false);

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(
                () => this._reader.ReadEntryAsync(Jane, ["mail"], TestContext.Current.CancellationToken));

            Assert.Contains(Jane, ex.Message);
        }

        [Fact]
        public async Task A_refused_bind_of_the_WriterAccount_is_a_transient_error_too()
        {
            this._directory.ConnectError = FakeLdap.Error(LdapException.InvalidCredentials);

            await Assert.ThrowsAsync<TransientHandlerException>(
                () => this._reader.ReadEntryAsync(Jane, ["mail"], TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task A_refused_read_is_a_DirectoryReadException_with_the_result_code()
        {
            this._directory.Script = static op => (op.StartsWith("read ", StringComparison.Ordinal) ? FakeLdap.Error(LdapException.InsufficientAccessRights) : null, false);

            DirectoryReadException ex = await Assert.ThrowsAsync<DirectoryReadException>(
                () => this._reader.ReadEntryAsync(Jane, ["mail"], TestContext.Current.CancellationToken));

            Assert.Equal(LdapException.InsufficientAccessRights, ex.ResultCode);
        }

        [Fact]
        public void The_service_gives_a_handler_that_takes_the_reader_its_reader()
        {
            ServiceCollection services = new();
            new Startup(new ConfigurationBuilder().Build(), new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
                .ConfigureBeryllium(services);
            using ServiceProvider service = services.BuildServiceProvider();
            IServiceProviderIsService registered = service.GetRequiredService<IServiceProviderIsService>();
            Assert.Null(HandlerConstructor.Problem(typeof(WithReader), registered));

            ServiceCollection fake = new();
            fake.AddSingleton<IDirectoryReader>(this._reader);
            using ServiceProvider provider = fake.BuildServiceProvider();
            IConfigurationSection section = new ConfigurationBuilder().Build().GetSection("Beryllium:Drivers:0");

            WithReader handler = Assert.IsType<WithReader>(HandlerConstructor.Create(typeof(WithReader), provider, new ConfigurationBuilder().Build(), section));

            Assert.Same(this._reader, handler.Reader);
        }

        [Fact]
        public void A_handler_that_takes_the_reader_needs_a_writer_account_with_a_password()
        {
            ServiceCollection services = new();
            services.AddSingleton<IDirectoryReader>(this._reader);
            using ServiceProvider provider = services.BuildServiceProvider();
            IServiceProviderIsService registered = provider.GetRequiredService<IServiceProviderIsService>();

            Assert.Contains("WriterAccount", HandlerConstructor.Problem(typeof(WithReader), registered, canRead: false));
            Assert.Contains("WriterAccount", HandlerConstructor.Problem(typeof(MaybeReader), registered, canRead: false));
            Assert.Null(HandlerConstructor.Problem(typeof(WithReader), registered, canRead: true));
            Assert.Null(HandlerConstructor.Problem(typeof(HandlerConstructorTests.WithSection), registered, canRead: false));
        }

        [Fact]
        public void DirectoryEntry_copies_attribute_values_and_refuses_blank_names_or_null_values()
        {
            byte[] raw = "jane@xiam.local"u8.ToArray();
            List<byte[]> list = [raw];
            DirectoryEntry entry = new(Jane, [new KeyValuePair<string, IReadOnlyList<byte[]>>("mail", list)]);

            raw[0] = (byte)'X';
            list.Clear();

            Assert.Equal("jane@xiam.local", entry.GetString("mail"));
            Assert.Throws<ArgumentException>(() => new DirectoryEntry(Jane, [new KeyValuePair<string, IReadOnlyList<byte[]>>(" ", [])]));
            Assert.Throws<ArgumentNullException>(() => new DirectoryEntry(Jane, [new KeyValuePair<string, IReadOnlyList<byte[]>>("mail", null!)]));
            Assert.Throws<ArgumentException>(() => new DirectoryEntry(Jane, [new KeyValuePair<string, IReadOnlyList<byte[]>>("mail", [null!])]));
        }

        public sealed class WithReader(IDirectoryReader reader) : HandlerConstructorTests.Handler
        {
            public IDirectoryReader Reader => reader;
        }

        public sealed class MaybeReader(IDirectoryReader? reader = null) : HandlerConstructorTests.Handler
        {
            public IDirectoryReader? Reader => reader;
        }

        [Fact]
        public void An_entry_has_no_attribute_without_values_and_one_of_each_name()
        {
            DirectoryEntry entry = new(Jane,
            [
                new("mail", []),
                new("title", [[1]]),
                new("TITLE", [[2]]),
            ]);

            Assert.False(entry.Has("mail"));
            Assert.Equal(["title"], entry.Attributes.Keys);
            Assert.Equal([[1], [2]], entry.GetBytes("Title"));
        }
    }
}