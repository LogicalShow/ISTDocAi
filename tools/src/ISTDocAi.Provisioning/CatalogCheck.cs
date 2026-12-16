using System.Text.Json;

namespace ISTDocAi.Provisioning;

public enum CatalogFailure { None, KeyRefused, Unreachable, Other }
public sealed record CatalogResult(bool Accepted, int ExitCode, string Message, CatalogFailure Failure = CatalogFailure.None);
public static class CatalogCheck
{
    public static async Task<CatalogResult> Verify(HttpClient client, string baseUrl, string apiKey, string expected)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Codes.BaseUrl(baseUrl) + "api/v2/catalog");
            request.Headers.Add("X-Api-Key", apiKey);
            using var response = await client.SendAsync(request);
            if ((int)response.StatusCode is 401 or 403) return new(false, 1, $"DocAi does not accept this key yet: has the DBA run register-consumer-{expected}.sql on the DocAi database? DocAi caches consumers for about 60 seconds.", CatalogFailure.KeyRefused);
            if ((int)response.StatusCode != 200) return new(false, 2, $"DocAi status {(int)response.StatusCode}. Ask the DocAi administrator to check service health.", CatalogFailure.Other);
            var invalidResponse = new CatalogResult(false, 2, "Invalid catalog response. Ask the DocAi administrator to check the service version.", CatalogFailure.Other);
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("IsSuccess", out var success) || success.ValueKind != JsonValueKind.True ||
                    !root.TryGetProperty("Value", out var value) || value.ValueKind != JsonValueKind.Object ||
                    !value.TryGetProperty("ConsumerCode", out var code) || code.ValueKind != JsonValueKind.String)
                    return invalidResponse;
                if (!string.Equals(code.GetString(), expected, StringComparison.Ordinal)) return new(false, 1, "DocAi consumer code differs. Check registration before activating.", CatalogFailure.Other);
                return new(true, 0, "DocAi consumer verified.");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return invalidResponse; }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return Unreachable(baseUrl, e.GetType().Name); }
    }

    internal static CatalogResult Unreachable(string baseUrl, string? exceptionType = null)
    {
        var detail = exceptionType is null ? "" : $" ({exceptionType})";
        return new(false, 2, $"This server cannot reach or does not trust {baseUrl}{detail}. Check service availability and certificate trust.", CatalogFailure.Unreachable);
    }
}
