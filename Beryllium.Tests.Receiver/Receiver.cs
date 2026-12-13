// Local test receiver for Beryllium's RestHandler.
// Usage: dotnet run --project Beryllium.Tests.Receiver -- <seed> <log file> [failFirst|down]
//   Checks X-Beryllium-Signature (HMAC-SHA256 with the seed over "{timestamp}.{deliveryId}.{raw body}") and answers 401
//   when it does not match, when X-Beryllium-Timestamp is more than 5 minutes from this clock, or when the same
//   signature was already accepted (a replay).
//   With failFirst, the first attempt of every delivery id gets 503, so the retry is exercised; with down, every request gets 503.
// Also: dotnet run --project Beryllium.Tests.Receiver -- touch <dn> set <value> | clear  (see Touch.cs)
// Building this project also builds Beryllium. While the service runs from Beryllium\bin, build this project once
// with the service stopped, then use "dotnet run --no-build --project ..." so the locked service exe is not rebuilt.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Beryllium.Tests.Receiver;

if (args is ["touch", .. var touchArgs])
{
    await Touch.RunAsync(touchArgs);
    return;
}
if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: <seed> <log file> [failFirst|down]  |  touch <dn> set <value> | clear");
    Environment.ExitCode = 2;
    return;
}

string seed = args[0], logFile = args[1];
bool failFirst = args.Length > 2 && args[2] == "failFirst";
bool down = args.Length > 2 && args[2] == "down";
byte[] key = Base32(seed);
var seen = new ConcurrentDictionary<string, int>();
var accepted = new ConcurrentDictionary<string, long>(); // signature -> timestamp, kept for the tolerance window
const long ToleranceSeconds = 300;
var logLock = new SemaphoreSlim(1, 1); // requests arrive in parallel when a filter has more than one worker

var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls("http://localhost:5080");
builder.Logging.ClearProviders();
var app = builder.Build();

app.MapPost("/beryllium/{filter}", async (string filter, HttpRequest request) =>
{
    // Verify over the raw bytes, before parsing: re-serialized JSON would not match.
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer);
    byte[] raw = buffer.ToArray();
    string body = System.Text.Encoding.UTF8.GetString(raw);
    string deliveryId = request.Headers["X-Beryllium-Delivery-Id"].ToString();
    string timestamp = request.Headers["X-Beryllium-Timestamp"].ToString();
    string signature = request.Headers["X-Beryllium-Signature"].ToString();
    int attempt = seen.AddOrUpdate(deliveryId, 1, (_, n) => n + 1);
    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    foreach (var old in accepted.Where(a => a.Value < now - ToleranceSeconds))
        accepted.TryRemove(old.Key, out _);

    string auth;
    if (!long.TryParse(timestamp, out long ts))
        auth = "INVALID(no timestamp)";
    else if (Math.Abs(now - ts) > ToleranceSeconds)
        auth = $"INVALID(skew {now - ts}s)";
    else if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Sign(key, timestamp, deliveryId, raw)),
                 System.Text.Encoding.ASCII.GetBytes(signature)))
        auth = "INVALID(signature)";
    else if (!accepted.TryAdd(signature, ts))
        auth = "INVALID(replay)";
    else
        auth = $"ok(skew {now - ts:+0;-0;0}s)";
    int status = !auth.StartsWith("ok") ? 401 : down || (failFirst && attempt == 1) ? 503 : 200;
    string line = $"{DateTime.Now:HH:mm:ss.fff} {filter} delivery={deliveryId} attempt={attempt} auth={auth} -> {status}\n  {body}\n";
    await logLock.WaitAsync();
    try
    {
        await File.AppendAllTextAsync(logFile, line);
        Console.Write(line);
    }
    finally
    {
        logLock.Release();
    }
    return Results.StatusCode(status);
});
app.Run();

static string Sign(byte[] key, string timestamp, string deliveryId, byte[] body)
{
    byte[] prefix = System.Text.Encoding.UTF8.GetBytes($"{timestamp}.{deliveryId}.");
    return "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(key, (byte[])[.. prefix, .. body]));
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
