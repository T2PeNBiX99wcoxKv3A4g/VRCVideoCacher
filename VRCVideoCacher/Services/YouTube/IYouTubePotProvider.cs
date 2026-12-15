using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace VRCVideoCacher.Services.YouTube;

public sealed record YouTubePotRequest(
    string ContentBinding,
    string? VideoId,
    string ClientName,
    string ClientVersion,
    string? VisitorData);

public sealed record YouTubePotResult(string PoToken, string? ContentBinding, DateTimeOffset? ExpiresAt);

public interface IYouTubePotProvider
{
    Task<YouTubePotResult?> GetPoTokenAsync(YouTubePotRequest request, CancellationToken ct = default);
}

public sealed class NullYouTubePotProvider : IYouTubePotProvider
{
    public static NullYouTubePotProvider Instance { get; } = new();

    public Task<YouTubePotResult?> GetPoTokenAsync(YouTubePotRequest request, CancellationToken ct = default) =>
        Task.FromResult<YouTubePotResult?>(null);
}

/// <summary>Client for the bundled bgutil HTTP server's <c>POST /get_pot</c> endpoint.</summary>
public sealed class BgUtilHttpPotProvider(HttpClient httpClient, string baseUrl, ILogger? log = null)
    : IYouTubePotProvider
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    public string BaseUrl { get; } = baseUrl.TrimEnd('/');

    public async Task<YouTubePotResult?> GetPoTokenAsync(YouTubePotRequest request, CancellationToken ct = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var context = new JObject
            {
                ["client"] = new JObject
                {
                    ["clientName"] = request.ClientName,
                    ["clientVersion"] = request.ClientVersion,
                    ["visitorData"] = request.VisitorData
                }
            };
            var payload = new JObject
            {
                ["bypass_cache"] = false,
                ["challenge"] = JValue.CreateNull(),
                ["content_binding"] = request.ContentBinding,
                ["disable_tls_verification"] = false,
                ["proxy"] = string.Empty,
                ["source_address"] = JValue.CreateNull(),
                ["innertube_context"] = context
            };
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/get_pot")
            {
                Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await httpClient.SendAsync(httpRequest, timeoutCts.Token);
            var text = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                log?.Debug("bgutil /get_pot returned {Status}: {Body}", (int)response.StatusCode, text);
                return null;
            }

            var json = JObject.Parse(text);
            if (json["error"]?.Value<string>() is { Length: > 0 } error)
            {
                log?.Warning("bgutil /get_pot failed: {Error}", error);
                return null;
            }

            var token = json["poToken"]?.Value<string>();
            if (string.IsNullOrEmpty(token))
                return null;
            var expires = DateTimeOffset.TryParse(json["expiresAt"]?.Value<string>(),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : (DateTimeOffset?)null;
            return new(token, json["contentBinding"]?.Value<string>() ?? request.ContentBinding, expires);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Debug(ex, "Failed to mint PO token via bgutil server at {BaseUrl}", BaseUrl);
            return null;
        }
    }
}
