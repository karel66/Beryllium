namespace Beryllium.Handlers;

/// <summary>Handles the changes of the filter "groups". Logs them; add group-specific processing here.</summary>
public sealed class GroupsHandler(ILogger<GroupsHandler> logger) : LoggingFilterHandler(logger);
