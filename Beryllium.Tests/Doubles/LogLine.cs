using Microsoft.Extensions.Logging;

namespace Beryllium.Tests.Doubles
{
    /// <summary>
    /// A line logged to a <see cref="RecordingLogger{T}"/>. <paramref name="Filter"/> is the filter it is tagged with (the
    /// <c>Filter</c> property, which routes it to the filter's trace file).
    /// </summary>
    internal sealed record LogLine(LogLevel Level, string Message, object? Filter, Exception? Exception);
}