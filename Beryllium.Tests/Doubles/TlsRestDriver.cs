using Beryllium.Drivers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A <see cref="NullDriverBase"/> with <see cref="RestSettings"/>, whose REST calls the tests make directly.</summary>
    internal sealed class TlsRestDriver(RestSettings settings) : NullDriverBase(settings)
    {
        public Task Call(string url, CancellationToken cancellationToken)
        {
            return CallRestAsync(HttpMethod.Post, url, new { id = 1 }, cancellationToken);
        }
    }
}