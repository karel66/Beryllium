using Beryllium.Commands;

namespace Beryllium.Tests
{
    public sealed class ProgramTests
    {
        [Fact]
        public void A_command_with_a_wrong_argument_is_still_a_command_and_does_not_start_the_service()
        {
            // Not through Main, which would set the exit code of the test run.
            Assert.Equal(2, Program.RunCommand([PendingCommand.Name, "--help"]));
            Assert.Equal(2, Program.RunCommand([ProtectCommand.Name, "--help"]));
        }

        [Theory]
        [InlineData("--pause")]
        [InlineData("--resume")]
        public void The_control_commands_do_not_start_the_service(string command) => Assert.Equal(2, Program.RunCommand([command, "users"]));

        [Fact]
        public void Arguments_that_name_no_command_are_the_services()
        {
            Assert.Null(Program.RunCommand([]));
            Assert.Null(Program.RunCommand(["--Beryllium:Host=ldap.test"]));
        }

        [Fact]
        public void Invalid_settings_stop_the_start_with_an_exit_code_and_a_log_line_instead_of_an_exception()
        {
            using ServiceFolder service = new();
            service.Beryllium["Host"] = "";
            service.Save();

            int exitCode = Program.RunService(service.Arguments, service.ServiceDirectory);

            Assert.Equal(ServiceStartFailure.InvalidConfiguration, exitCode);
            string log = File.ReadAllText(Assert.Single(Directory.GetFiles(service.File("logs"))));
            Assert.Contains("[FTL] Beryllium did not start because the configuration is invalid:", log);
            Assert.Contains("Host", log);
        }

        [Fact]
        public void Log_settings_that_prevent_a_log_file_stop_the_start_with_an_exit_code_instead_of_an_exception()
        {
            using ServiceFolder service = new();

            int exitCode = Program.RunService([.. service.Arguments, "--FileLogging:MinimumLevel=Info"], service.ServiceDirectory);

            Assert.Equal(ServiceStartFailure.InvalidConfiguration, exitCode);
            Assert.False(Directory.Exists(service.File("logs")) && Directory.GetFiles(service.File("logs")).Length > 0);
        }

        [Fact]
        public void The_commands_know_the_Development_environment_in_any_case_as_the_host_does()
        {
            Assert.Equal(Directory.GetCurrentDirectory(), Program.CommandContentRoot("Development"));
            Assert.Equal(Directory.GetCurrentDirectory(), Program.CommandContentRoot("development"));
            Assert.Equal(AppContext.BaseDirectory, Program.CommandContentRoot("Production"));
            Assert.Equal(AppContext.BaseDirectory, Program.CommandContentRoot(null));
        }
    }
}