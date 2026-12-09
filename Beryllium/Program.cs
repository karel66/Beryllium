using Beryllium;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Logging;
using Beryllium.Monitoring;
using Beryllium.Options;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);

// Runs as a Windows service when started by the SCM, as a console app otherwise.
// Also sets the content root to the exe folder.
builder.Services.AddWindowsService(o => o.ServiceName = "Beryllium");

// Rolling log files instead of the Event Log. A bad or unwritable log folder throws here, so the service fails to start.
var logger = builder.AddBerylliumLogging(AppContext.BaseDirectory);

try
{
    builder.Services.AddOptions<EDirectoryOptions>()
        .Bind(builder.Configuration.GetSection(EDirectoryOptions.SectionName))
        .Validate(o => !string.IsNullOrWhiteSpace(o.Host), "EDirectory:Host is required.")
        .Validate(o => o.Filters.Count > 0, "At least one entry in EDirectory:Filters is required.")
        .Validate(o => o.Filters.All(s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.BaseDn)),
            "Every entry in EDirectory:Filters needs a Name and BaseDn.")
        .Validate(o => o.Filters.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == o.Filters.Count,
            "Names in EDirectory:Filters must be unique.")
        .Validate(o => o.Filters.All(s => s.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0),
            "Names in EDirectory:Filters must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they name the pending-events folders.")
        .ValidateOnStart();

    builder.Services.AddSingleton<LdapConnectionFactory>();
    builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<EDirectoryOptions>>().Value);
    builder.Services.AddSingleton<EventMonitor>();
    builder.Services.AddSingleton<IFilterHandlerFactory, FilterHandlerFactory>(); // users -> UsersHandler, groups -> GroupsHandler
    builder.Services.AddSingleton<IValidateOptions<EDirectoryOptions>, FilterHandlerValidator>(); // fails startup if a class is missing
    builder.Services.AddSingleton<IValidateOptions<EDirectoryOptions>, FilterServiceAccountValidator>(); // DN and password together

    builder.Services.AddHostedService<Worker>();

    builder.Build().Run();
}
catch (OptionsValidationException ex)
{
    // The host has already logged this exception with its stack trace; here just list what to fix.
    logger.Fatal("Beryllium did not start because the configuration is invalid:{Errors}",
        string.Concat(ex.Failures.Select(f => Environment.NewLine + "  - " + f)));
    throw;
}
catch (Exception ex)
{
    logger.Fatal(ex, "Beryllium stopped because of an error.");
    throw;
}
finally
{
    logger.Dispose(); // flushes the last lines to the file
}
