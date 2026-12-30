using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Configuration;

namespace QuantConnect.Brokerages.OKX;

internal sealed class OKXRequestException(string code, string message) : InvalidOperationException($"OKX {code}: {message}")
{
    internal string Code { get; } = code;
}

internal sealed record Settings(string Key, string Secret, string Passphrase, bool Demo)
{
    public bool Authenticated => !string.IsNullOrWhiteSpace(Key);

    internal static Dictionary<string, string> Configuration => new()
    {
        ["okx-api-key"] = Config.Get("okx-api-key"),
        ["okx-api-secret"] = Config.Get("okx-api-secret"),
        ["okx-passphrase"] = Config.Get("okx-passphrase"),
        ["okx-demo"] = Config.Get("okx-demo", "true")
    };

    internal static Settings Read(Dictionary<string, string> data)
    {
        string Get(string name) => data.GetValueOrDefault("okx-" + name, "");
        var settings = new Settings(Get("api-key"), Get("api-secret"), Get("passphrase"),
            bool.Parse(data.GetValueOrDefault("okx-demo", "true")));
        if (new[] { settings.Key, settings.Secret, settings.Passphrase }.Count(string.IsNullOrWhiteSpace) is 1 or 2)
            throw new ArgumentException("Provide all three OKX credentials or none for public data.");
        return settings;
    }

    public override string ToString() => $"OKX (demo={Demo}, authenticated={Authenticated})";
}

internal static class JsonFields
{
    internal static string Text(this JToken row, string key) => (string)row[key] ?? "";
    internal static string Required(this JToken row, string key)
    {
        var value = row.Text(key);
        return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException($"Missing OKX field: {key}");
    }
    internal static JObject One(this JArray rows) => rows.Count == 1 && rows[0] is JObject row
        ? row : throw new InvalidDataException("Expected one OKX response record.");
    internal static decimal Number(this JToken row, string key) => decimal.Parse(row.Required(key), NumberStyles.Float, CultureInfo.InvariantCulture);
    internal static decimal Optional(this JToken row, string key) => row.Text(key) == "" ? 0 : row.Number(key);
    internal static string Wire(this decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
    internal static DateTime Utc(this JToken ms) => DateTimeOffset.FromUnixTimeMilliseconds((long)ms).UtcDateTime;
}

internal sealed partial class ExchangeClient : IDisposable
{
    private readonly Settings _settings;
    private readonly HttpClient _http;
    private readonly object _rateLock = new();
    private long _nextRequest;
    internal bool Authenticated => _settings.Authenticated;

    internal Uri PrivateSocketUrl { get; }

    internal ExchangeClient(Settings settings) : this(settings, new HttpClientHandler { AllowAutoRedirect = false })
    {
        if (Authenticated) PrivateSocketUrl = new Uri(SocketUrl, "private");
    }

    // A supplied HTTP transport is self-contained, including for offline order replay.
    internal ExchangeClient(Settings settings, HttpMessageHandler handler)
    {
        _settings = settings;
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(RestUrl), Timeout = TimeSpan.FromSeconds(12)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LEAN-OKX/1.0");
    }

    private string Sign(string prehash)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_settings.Secret), Encoding.UTF8.GetBytes(prehash));
        return Convert.ToBase64String(hash);
    }

    private JArray Request(string path, bool signed = false, JObject payload = null, CancellationToken token = default)
    {
        if (signed && !Authenticated) throw new InvalidOperationException("OKX credentials required.");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return RequestOnce(path, signed, payload, token);
            }
            catch (Exception ex) when (payload == null && attempt < 3 && !token.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException)
            {
                Task.Delay(250 * attempt, token).GetAwaiter().GetResult();
            }
        }
    }

    private JArray RequestOnce(string path, bool signed, JObject payload, CancellationToken token)
    {
        // Sign only after waiting. Never retry a POST blindly on timeout.
        lock (_rateLock)
        {
            token.ThrowIfCancellationRequested();
            var wait = _nextRequest - Environment.TickCount64;
            if (wait > 0) Task.Delay((int)wait, token).GetAwaiter().GetResult();
            _nextRequest = Environment.TickCount64 + 125;
        }
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, path);
        var body = payload?.ToString(Formatting.None) ?? "";
        if (payload != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (_settings.Demo) request.Headers.Add(DemoHeader, "1");
        if (signed)
        {
            var timestamp = Timestamp(DateTimeOffset.UtcNow);
            var prehash = timestamp + request.Method.Method + path + body;
            request.Headers.Add(HeaderPrefix + "KEY", _settings.Key);
            request.Headers.Add(HeaderPrefix + "PASSPHRASE", _settings.Passphrase);
            request.Headers.Add(HeaderPrefix + "TIMESTAMP", timestamp);
            request.Headers.Add(HeaderPrefix + "SIGN", Sign(prehash));
        }
        using var response = _http.SendAsync(request, token).GetAwaiter().GetResult();
        // Proxies can return HTML or an empty body while OKX is unavailable.
        if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
            response.EnsureSuccessStatusCode();
        JObject envelope;
        try
        {
            envelope = JObject.Parse(response.Content.ReadAsStringAsync(token).GetAwaiter().GetResult());
        }
        catch (JsonReaderException)
        {
            throw new HttpRequestException($"Invalid OKX response (HTTP {(int)response.StatusCode}).");
        }
        var code = envelope.Required("code");
        if (code != Success)
        {
            var detail = (envelope["data"] as JArray)?.First as JObject;
            var subCode = detail?.Text("sCode");
            if (IsAmbiguous(code) || IsAmbiguous(subCode) || code is "50011" or "50040")
                throw new HttpRequestException($"OKX {code} {subCode}: {envelope["msg"]}");
            throw new OKXRequestException(string.IsNullOrEmpty(subCode) ? code : subCode,
                $"{envelope["msg"]} {detail?["sMsg"]}".Trim());
        }
        response.EnsureSuccessStatusCode();
        return envelope["data"] as JArray ?? throw new InvalidDataException("Missing OKX response data");
    }

    public void Dispose() => _http.Dispose();
}
