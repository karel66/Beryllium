using System.Text;

using Beryllium.API;

namespace Beryllium.Handlers;

/// <summary>Base for filter handlers: writes every change to the log. Override <see cref="HandleAsync"/> to do more.</summary>
public abstract class LoggingFilterHandler(ILogger logger) : IDirectoryChangeHandler
{
    private const int MaxValueLength = 200;

    protected ILogger Logger { get; } = logger;

    public virtual Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
    {
        Logger.LogInformation(
            "[{Search}] {ChangeType} ({EventType}) {Dn}{PreviousDn}{Details} by {Perpetrator} at {ChangeTime:u} (event {EventId})",
            change.SearchName,
            change.ChangeType,
            change.EventType,
            change.Dn,
            change.PreviousDn is null ? "" : $" (was {change.PreviousDn})",
            Describe(change.AttributeChanges),
            change.Perpetrator ?? "?",
            change.ChangeTime,
            change.EventId);
        return Task.CompletedTask;
    }

    protected static string Describe(IReadOnlyList<AttributeChange> changes)
    {
        var details = new StringBuilder();
        foreach (var attr in changes)
        {
            details.Append(' ').Append(attr.Attribute).Append(' ').Append(attr.Kind);
            if (attr.AddedValues.Count > 0)
            {
                details.Append(" +").Append(Join(attr.AddedValues));
            }

            if (attr.RemovedValues.Count > 0)
            {
                details.Append(" -").Append(Join(attr.RemovedValues));
            }

            if (attr.Kind == AttributeChangeKind.Removed && attr.RemovedValues.Count == 0)
            {
                details.Append(" (all values)");
            }
        }
        return details.ToString();
    }

    private static string Join(IReadOnlyList<string> values) =>
        "[" + string.Join(", ", values.Select(v => v.Length > MaxValueLength ? v[..MaxValueLength] + "…" : v)) + "]";
}