namespace Beryllium.Handlers;

/// <summary>Handles the changes of the filter "users". Logs them; add user-specific processing here.</summary>
public sealed class UsersHandler(ILogger<UsersHandler> logger) : LoggingFilterHandler(logger);
