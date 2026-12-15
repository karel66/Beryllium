using Microsoft.Extensions.Options;

namespace Beryllium.Options
{
    /// <summary>
    /// Stops startup when a filter's <c>Account</c> is still a plain DN string, the form before write-back. Bound to
    /// <see cref="Credentials"/>, such a value would come out empty and silently turn off loopback prevention, so
    /// the raw configuration is checked instead.
    /// </summary>
    public sealed class AccountFormValidator(IConfiguration configuration) : IValidateOptions<BerylliumOptions>
    {
        public ValidateOptionsResult Validate(string? name, BerylliumOptions options)
        {
            List<string> problems = [];
            foreach (IConfigurationSection filter in configuration.GetSection($"{BerylliumOptions.SectionName}:Filters").GetChildren())
            {
                IConfigurationSection account = filter.GetSection("Account");
                if (!string.IsNullOrWhiteSpace(account.Value))
                {
                    problems.Add($"{account.Path} (filter \"{filter["Name"]}\") is a DN string; it is now an object: " +
                        $"\"Account\": {{ \"User\": \"{account.Value.Trim()}\" }}, with a \"Password\" from Beryllium.exe --protect " +
                        "when the filter's receiver writes changes back.");
                }
            }
            return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
        }
    }
}