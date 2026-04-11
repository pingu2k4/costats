using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace costats.Infrastructure.Providers;

/// <summary>
/// Fetches Codex (OpenAI) usage data via the ChatGPT backend API.
/// This provides accurate utilization percentages directly from OpenAI.
/// </summary>
public sealed class CodexOAuthUsageFetcher : IDisposable
{
    private const string BaseUrl = "https://chatgpt.com/backend-api/";
    private const string UsagePath = "wham/usage";

    private readonly HttpClient _httpClient;
    private readonly string? _authFilePath;

    public CodexOAuthUsageFetcher()
    {
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(10)
        };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "costats");
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public CodexOAuthUsageFetcher(string authFilePath) : this()
    {
        _authFilePath = authFilePath;
    }

    public async Task<CodexOAuthUsageResult?> FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            var credentials = await LoadCredentialsAsync(cancellationToken).ConfigureAwait(false);
            if (credentials?.AccessToken is null)
            {
                return null;
            }

            var firstAttempt = await TryFetchAsync(credentials, cancellationToken).ConfigureAwait(false);
            if (firstAttempt is not null)
            {
                return firstAttempt;
            }

            if (!string.IsNullOrWhiteSpace(credentials.RefreshToken) || IsLikelyExpired(credentials))
            {
                await TryDelegatedRefreshAsync(cancellationToken).ConfigureAwait(false);
                credentials = await LoadCredentialsAsync(cancellationToken).ConfigureAwait(false);
                if (credentials?.AccessToken is null)
                {
                    return null;
                }

                return await TryFetchAsync(credentials, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<CodexOAuthUsageResult?> TryFetchAsync(CodexCredentials credentials, CancellationToken cancellationToken)
    {
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);

        if (_httpClient.DefaultRequestHeaders.Contains("ChatGPT-Account-Id"))
        {
            _httpClient.DefaultRequestHeaders.Remove("ChatGPT-Account-Id");
        }

        if (!string.IsNullOrEmpty(credentials.AccountId))
        {
            _httpClient.DefaultRequestHeaders.Add("ChatGPT-Account-Id", credentials.AccountId);
        }

        using var response = await _httpClient.GetAsync(UsagePath, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseResponse(content);
    }

    private async Task<CodexCredentials?> LoadCredentialsAsync(CancellationToken cancellationToken)
    {
        var authPath = ResolveAuthPath();
        if (!File.Exists(authPath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(authPath, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("tokens", out var tokens))
            {
                return new CodexCredentials(
                    tokens.TryGetProperty("access_token", out var at) ? at.GetString() : null,
                    tokens.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
                    tokens.TryGetProperty("account_id", out var aid) ? aid.GetString() : null,
                    tokens.TryGetProperty("id_token", out var idt) ? idt.GetString() : null);
            }

            if (root.TryGetProperty("OPENAI_API_KEY", out var apiKey))
            {
                return new CodexCredentials(apiKey.GetString(), null, null, null);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task TryDelegatedRefreshAsync(CancellationToken cancellationToken)
    {
        var authPath = ResolveAuthPath();
        if (!File.Exists(authPath))
        {
            return;
        }

        var tempHome = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "costats",
            "codex-refresh",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempHome);
        var tempAuthPath = Path.Combine(tempHome, "auth.json");
        File.Copy(authPath, tempAuthPath, true);

        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = "codex",
                Arguments = "login status",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            process.StartInfo.EnvironmentVariables["CODEX_HOME"] = tempHome;

            process.Start();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (File.Exists(tempAuthPath))
            {
                File.Copy(tempAuthPath, authPath, true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort refresh only.
        }
        finally
        {
            try
            {
                Directory.Delete(tempHome, true);
            }
            catch
            {
                // Ignore temp cleanup failures.
            }
        }
    }

    private string ResolveAuthPath()
    {
        if (!string.IsNullOrWhiteSpace(_authFilePath))
        {
            return _authFilePath;
        }

        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(codexHome))
        {
            return Path.Combine(codexHome.Trim(), "auth.json");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".codex", "auth.json");
    }

    private static bool IsLikelyExpired(CodexCredentials credentials)
    {
        if (string.IsNullOrWhiteSpace(credentials.IdToken))
        {
            return false;
        }

        try
        {
            var parts = credentials.IdToken.Split('.');
            if (parts.Length < 2)
            {
                return false;
            }

            var payload = parts[1]
                .Replace('-', '+')
                .Replace('_', '/');

            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            return DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()) <= DateTimeOffset.UtcNow.AddMinutes(1);
        }
        catch
        {
            return false;
        }
    }

    private static CodexOAuthUsageResult? ParseResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? planType = null;
            double? primaryUsedPercent = null;
            DateTimeOffset? primaryResetsAt = null;
            int? primaryWindowSeconds = null;
            double? secondaryUsedPercent = null;
            DateTimeOffset? secondaryResetsAt = null;
            int? secondaryWindowSeconds = null;
            double? creditBalance = null;
            var hasCredits = false;

            if (root.TryGetProperty("plan_type", out var pt) && pt.ValueKind == JsonValueKind.String)
            {
                planType = pt.GetString();
            }

            if (root.TryGetProperty("rate_limit", out var rateLimit))
            {
                if (rateLimit.TryGetProperty("primary_window", out var primary))
                {
                    if (primary.TryGetProperty("used_percent", out var up) && up.ValueKind == JsonValueKind.Number)
                    {
                        primaryUsedPercent = up.GetDouble();
                    }

                    if (primary.TryGetProperty("reset_at", out var ra) && ra.ValueKind == JsonValueKind.Number)
                    {
                        primaryResetsAt = DateTimeOffset.FromUnixTimeSeconds(ra.GetInt64());
                    }

                    if (primary.TryGetProperty("limit_window_seconds", out var lws) && lws.ValueKind == JsonValueKind.Number)
                    {
                        primaryWindowSeconds = lws.GetInt32();
                    }
                }

                if (rateLimit.TryGetProperty("secondary_window", out var secondary))
                {
                    if (secondary.TryGetProperty("used_percent", out var up) && up.ValueKind == JsonValueKind.Number)
                    {
                        secondaryUsedPercent = up.GetDouble();
                    }

                    if (secondary.TryGetProperty("reset_at", out var ra) && ra.ValueKind == JsonValueKind.Number)
                    {
                        secondaryResetsAt = DateTimeOffset.FromUnixTimeSeconds(ra.GetInt64());
                    }

                    if (secondary.TryGetProperty("limit_window_seconds", out var lws) && lws.ValueKind == JsonValueKind.Number)
                    {
                        secondaryWindowSeconds = lws.GetInt32();
                    }
                }
            }

            if (root.TryGetProperty("credits", out var credits))
            {
                if (credits.TryGetProperty("has_credits", out var hc) && hc.ValueKind == JsonValueKind.True)
                {
                    hasCredits = true;
                }

                if (credits.TryGetProperty("balance", out var bal))
                {
                    if (bal.ValueKind == JsonValueKind.Number)
                    {
                        creditBalance = bal.GetDouble();
                    }
                    else if (bal.ValueKind == JsonValueKind.String && double.TryParse(bal.GetString(), out var parsed))
                    {
                        creditBalance = parsed;
                    }
                }
            }

            return new CodexOAuthUsageResult(
                planType,
                primaryUsedPercent,
                primaryResetsAt,
                primaryWindowSeconds,
                secondaryUsedPercent,
                secondaryResetsAt,
                secondaryWindowSeconds,
                hasCredits,
                creditBalance,
                DateTimeOffset.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private sealed record CodexCredentials(
        string? AccessToken,
        string? RefreshToken,
        string? AccountId,
        string? IdToken);
}

public sealed record CodexOAuthUsageResult(
    string? PlanType,
    double? PrimaryUsedPercent,
    DateTimeOffset? PrimaryResetsAt,
    int? PrimaryWindowSeconds,
    double? SecondaryUsedPercent,
    DateTimeOffset? SecondaryResetsAt,
    int? SecondaryWindowSeconds,
    bool HasCredits,
    double? CreditBalance,
    DateTimeOffset FetchedAt);
