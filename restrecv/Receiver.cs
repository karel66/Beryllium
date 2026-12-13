#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0-windows

// Local test receiver for Beryllium's RestHandler.
// Usage: dotnet run Receiver.cs -- <seed> <log file> [failFirst|down]
//   Checks "Authorization: TOTP <code>" against the seed (+-2 one-second steps), answers 401 when it does not match.
//   With failFirst, the first attempt of every delivery id gets 503, so the retry is exercised; with down, every request gets 503.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;

string seed = args[0], logFile = args[1];
bool failFirst = args.Length > 2 && args[2] == "failFirst";
bool down = args.Length > 2 && args[2] == "down";
byte[] key = Base32(seed);
var seen = new ConcurrentDictionary<string, int>();

var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls("http://localhost:5080");
builder.Logging.ClearProviders();
var app = builder.Build();

app.MapPost("/beryllium/{filter}", async (string filter, HttpRequest request) =>
{
    string body = await new StreamReader(request.Body).ReadToEndAsync();
    string auth = request.Headers.Authorization.ToString();
    string deliveryId = request.Headers["X-Beryllium-Delivery-Id"].ToString();
    string eventIdHeader = request.Headers["X-Beryllium-Event-Id"].ToString();
    int attempt = seen.AddOrUpdate(deliveryId, 1, (_, n) => n + 1);
    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    int? drift = null;
    if (auth.StartsWith("TOTP ") && auth.Length == 13)
        for (int d = -2; d <= 2 && drift is null; d++)
            if (CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Code(key, now + d)), System.Text.Encoding.ASCII.GetBytes(auth[5..])))
                drift = d;
    int status = drift is null ? 401 : down || (failFirst && attempt == 1) ? 503 : 200;
    string line = $"{DateTime.Now:HH:mm:ss.fff} {filter} delivery={deliveryId} eventIdHeader={eventIdHeader} attempt={attempt} auth={(drift is null ? "INVALID" : $"ok(step {drift:+0;-0;0})")} -> {status}\n  {body}\n";
    await File.AppendAllTextAsync(logFile, line);
    Console.Write(line);
    return Results.StatusCode(status);
});
app.Run();

static string Code(byte[] key, long counter)
{
    Span<byte> message = stackalloc byte[8];
    BinaryPrimitives.WriteInt64BigEndian(message, counter);
    var hash = HMACSHA1.HashData(key, message.ToArray());
    int offset = hash[^1] & 0x0F;
    int value = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7FFF_FFFF;
    return (value % 100_000_000).ToString("D8");
}

static byte[] Base32(string text)
{
    const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    var bytes = new byte[text.Length * 5 / 8];
    int buffer = 0, bits = 0, index = 0;
    foreach (char c in text.ToUpperInvariant())
    {
        buffer = (buffer << 5) | alphabet.IndexOf(c);
        bits += 5;
        if (bits >= 8) { bits -= 8; bytes[index++] = (byte)(buffer >> bits); buffer &= (1 << bits) - 1; }
    }
    return bytes;
}
