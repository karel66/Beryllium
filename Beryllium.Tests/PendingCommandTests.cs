using Beryllium.Commands;
using Beryllium.Monitoring;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    /// <summary>Beryllium.exe --pending.</summary>
    public sealed class PendingCommandTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-pending-" + Guid.NewGuid().ToString("N"));
        private readonly StringWriter _output = new();
        private readonly StringWriter _error = new();

        public void Dispose()
        {
            this._output.Dispose();
            this._error.Dispose();
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        private int Run(params string[] args) => this.RunWith([], args);

        private int RunWith(Dictionary<string, string?> more, params string[] args) => PendingCommand.Run(args, this._output, this._error, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:PendingEventsDirectory"] = this._dir,
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:1:Name"] = "groups",
            }).AddInMemoryCollection(more).Build());

        [Theory]
        [InlineData("--help")]
        [InlineData("--Beryllium:PendingEventsDirectory=D:\\Spool")]
        public void An_argument_is_refused_with_the_usage(string argument)
        {
            Assert.Equal(2, Run(argument));
            Assert.Contains(argument, this._error.ToString());
            Assert.Contains("Usage: Beryllium.exe --pending", this._error.ToString());
            Assert.Empty(this._output.ToString());
        }

        [Fact]
        public void A_folder_that_cannot_be_a_path_is_reported()
        {
            Assert.Equal(2, RunWith(new() { ["Beryllium:PendingEventsDirectory"] = $@"C:\{new string('a', 40_000)}" }));
            Assert.Contains("from the settings", this._error.ToString());
        }

        [Fact]
        public void The_events_of_each_driver_are_counted_while_the_service_has_the_database_open()
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            _ = store.Insert("users", "{}");
            store.Poison(store.Insert("users", "{}"), "unreadable");
            _ = store.Insert("old", "{}");
            store.Flush();

            Assert.Equal(0, Run());

            string[] lines = this._output.ToString().Split(Environment.NewLine);
            Assert.Contains(lines, static l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["users", "1", "1"]);
            Assert.Contains(lines, static l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["groups", "0", "0"]);
            Assert.Contains(lines, static l => l.StartsWith("old", StringComparison.Ordinal) && l.EndsWith("(not configured)", StringComparison.Ordinal));
        }

        [Fact]
        public void Another_setting_that_is_wrong_does_not_keep_the_events_from_being_listed()
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            _ = store.Insert("users", "{}");

            Assert.Equal(0, RunWith(new() { ["Beryllium:Port"] = "many", ["Beryllium:Drivers:0:Filter:Scope"] = "Everywhere" }));
            Assert.Contains("users", this._output.ToString());
        }

        [Fact]
        public void A_damaged_database_is_reported()
        {
            Directory.CreateDirectory(this._dir);
            File.WriteAllText(Path.Combine(this._dir, SpoolStore.DatabaseName), new string('x', 8192));

            Assert.Equal(2, Run());
            Assert.Contains($"Cannot read the pending-events database in {this._dir}", this._error.ToString());
        }

        [Fact]
        public void Without_a_database_it_says_so()
        {
            Assert.Equal(1, Run());
            Assert.Contains($"No pending-events database in {this._dir}", this._error.ToString());
        }
    }
}