using System.Text.Json;
using System.Text.RegularExpressions;

namespace Beryllium.Options
{
    /// <summary>
    /// Reads the service's settings again while it runs, from everywhere it read them at startup (files, environment,
    /// command line). The settings the service runs with do not change by that.
    /// </summary>
    /// <param name="sources">The host's own list, so that it has every source by the time the settings are read again.</param>
    public sealed partial class SettingsSource(IList<IConfigurationSource> sources)
    {
        /// <summary>The settings as they are now. Not to be disposed: it shares the host's basic settings with the service's own.</summary>
        /// <exception cref="InvalidOperationException">A settings file cannot be read; the message names it and says why, without what is in it.</exception>
        public IConfigurationRoot Read()
        {
            ConfigurationBuilder builder = new();
            foreach (IConfigurationSource source in sources)
            {
                _ = builder.Add(source);
            }

            try
            {
                return builder.Build();
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw Unreadable(ex);
            }
        }

        /// <summary>The error for a settings file that cannot be read: which one and why, without what is in it.</summary>
        internal static InvalidOperationException Unreadable(Exception ex)
        {
            return new InvalidOperationException(ex.GetBaseException() switch
            {
                // Its message quotes the file, which may be a password with a quotation mark missing.
                JsonException json => $"{ex.Message} It is not valid JSON at line {json.LineNumber + 1}, position {json.BytePositionInLine + 1}.",
                { } cause when ReferenceEquals(cause, ex) => ex.Message,
                { } cause => $"{ex.Message} {cause.Message}",
            }, ex);
        }

        /// <summary>
        /// The service's settings of <paramref name="configuration"/>. A value of the wrong type is an
        /// <see cref="InvalidOperationException"/> that names the setting, but not the value as .NET's own message does.
        /// </summary>
        internal static BerylliumOptions Bind(IConfiguration configuration)
        {
            try
            {
                return configuration.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>() ?? new();
            }
            catch (InvalidOperationException ex)
            {
                Match where = SettingAndType().Match(ex.Message);
                throw new InvalidOperationException(where.Success
                    ? $"{where.Groups["setting"].Value}: the value is not of the type {where.Groups["type"].Value}."
                    : "A setting has a value of the wrong type.", ex);
            }
        }

        /// <summary>The end of .NET's message; the value is in front of it.</summary>
        [GeneratedRegex(@"at '(?<setting>[^']*)' to type '(?<type>[^']*)'\.$", RegexOptions.RightToLeft)]
        private static partial Regex SettingAndType();
    }
}