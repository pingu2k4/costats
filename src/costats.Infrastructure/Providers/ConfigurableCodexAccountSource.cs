using costats.Application.Pulse;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Expense;
using costats.Infrastructure.Usage;
using static costats.Core.Pulse.UsageFormatter;

namespace costats.Infrastructure.Providers;

public sealed class ConfigurableCodexAccountSource : ISignalSource, IDisposable
{
    private static readonly TimeSpan DefaultSessionDuration = TimeSpan.FromHours(3);
    private static readonly TimeSpan DefaultWeekDuration = TimeSpan.FromDays(7);

    private readonly AppSettings _settings;
    private readonly int _slot;
    private readonly UsageLogScanner _scanner = new();
    private readonly ExpenseAnalyzer _expenseAnalyzer = new();

    public ConfigurableCodexAccountSource(AppSettings settings, int slot)
    {
        _settings = settings;
        _slot = slot;
    }

    public ProviderProfile Profile => new(
        _slot == 1 ? "codex:slot1" : "codex:slot2",
        GetDisplayName(),
        "#58E6C5");

    public async Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
    {
        var account = GetAccount();
        var displayName = GetDisplayName();
        var now = DateTimeOffset.UtcNow;

        if (!_settings.DualCodexEnabled || string.IsNullOrWhiteSpace(account.AuthFilePath) || !File.Exists(account.AuthFilePath))
        {
            return Empty(displayName, now);
        }

        using var oauthFetcher = new CodexOAuthUsageFetcher(account.AuthFilePath);
        var oauthTask = oauthFetcher.FetchAsync(cancellationToken);

        var configDir = Path.GetDirectoryName(account.AuthFilePath);
        UsageLogResult logResult = new(0, 0, null, null, null);
        ConsumptionDigest? consumption = null;

        if (!string.IsNullOrWhiteSpace(configDir) && Directory.Exists(Path.Combine(configDir, "sessions")))
        {
            logResult = await _scanner.ScanCodexAsync(configDir, cancellationToken).ConfigureAwait(false);
            consumption = await SafeAnalyzeExpenseAsync(configDir, cancellationToken).ConfigureAwait(false);
        }

        var oauthResult = await oauthTask.ConfigureAwait(false);
        if (oauthResult is null && logResult.SessionTokens == 0 && logResult.WeekTokens == 0)
        {
            return Empty(displayName, now);
        }

        var sessionUsedPercent = oauthResult?.PrimaryUsedPercent;
        var weeklyUsedPercent = oauthResult?.SecondaryUsedPercent;

        var sessionDuration = oauthResult?.PrimaryWindowSeconds is not null
            ? TimeSpan.FromSeconds(oauthResult.PrimaryWindowSeconds.Value)
            : DefaultSessionDuration;

        var weekDuration = oauthResult?.SecondaryWindowSeconds is not null
            ? TimeSpan.FromSeconds(oauthResult.SecondaryWindowSeconds.Value)
            : DefaultWeekDuration;

        var usage = new UsagePulse(
            ProviderId: Profile.ProviderId,
            CapturedAt: oauthResult?.FetchedAt ?? logResult.LatestTimestamp ?? now,
            SessionUsed: sessionUsedPercent is not null ? (long)Math.Round(sessionUsedPercent.Value) : logResult.SessionTokens > 0 ? logResult.SessionTokens : null,
            SessionLimit: sessionUsedPercent is not null ? 100 : null,
            WeekUsed: weeklyUsedPercent is not null ? (long)Math.Round(weeklyUsedPercent.Value) : logResult.WeekTokens > 0 ? logResult.WeekTokens : null,
            WeekLimit: weeklyUsedPercent is not null ? 100 : null,
            SpendingBucket: oauthResult is { HasCredits: true, CreditBalance: not null } && oauthResult.CreditBalance.Value > 0
                ? MonetaryBucket.ForPrepaidBalance((decimal)oauthResult.CreditBalance.Value)
                : null,
            Consumption: consumption,
            SessionWindow: new QuotaWindow(sessionDuration, oauthResult?.PrimaryResetsAt ?? CalculateSessionReset(logResult.SessionStart, now, sessionDuration)),
            WeekWindow: new QuotaWindow(weekDuration, oauthResult?.SecondaryResetsAt ?? CalculateWeeklyReset(now)));

        return new ProviderReading(
            Usage: usage,
            Identity: new IdentityCard(Profile.ProviderId, displayName, null, null, FormatPlanText(oauthResult?.PlanType), "OAuth"),
            StatusSummary: oauthResult is not null
                ? $"Updated {FormatRelativeTime(oauthResult.FetchedAt, now)}"
                : $"Updated {FormatRelativeTime(logResult.LatestTimestamp ?? now, now)}",
            CapturedAt: usage.CapturedAt,
            Confidence: oauthResult is not null ? ReadingConfidence.High : ReadingConfidence.Medium,
            Source: oauthResult is not null ? ReadingSource.Api : ReadingSource.LocalLog);
    }

    private ProviderReading Empty(string displayName, DateTimeOffset now)
    {
        return new ProviderReading(
            Usage: new UsagePulse(Profile.ProviderId, now, null, null, null, null, null, null, null, null),
            Identity: new IdentityCard(Profile.ProviderId, displayName, null, null, "Plus", "OAuth"),
            StatusSummary: "No data yet",
            CapturedAt: now,
            Confidence: ReadingConfidence.Low,
            Source: ReadingSource.Unknown);
    }

    private CodexAccountSettings GetAccount() => _slot == 1 ? _settings.CodexAccountOne : _settings.CodexAccountTwo;

    private string GetDisplayName()
    {
        var name = GetAccount().Name;
        return string.IsNullOrWhiteSpace(name) ? $"Codex {_slot}" : $"Codex ({name.Trim()})";
    }

    private async Task<ConsumptionDigest?> SafeAnalyzeExpenseAsync(string configDir, CancellationToken cancellationToken)
    {
        try
        {
            return await _expenseAnalyzer.AnalyzeCodexAsync(Path.Combine(configDir, "sessions"), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatPlanText(string? planType)
    {
        if (string.IsNullOrWhiteSpace(planType))
        {
            return "Plus";
        }

        return char.ToUpper(planType[0]) + planType[1..].ToLowerInvariant();
    }

    private static DateTimeOffset? CalculateSessionReset(DateTimeOffset? sessionStart, DateTimeOffset now, TimeSpan sessionDuration)
    {
        if (sessionStart is null)
        {
            return now + sessionDuration;
        }

        var elapsed = now - sessionStart.Value;
        return elapsed >= sessionDuration ? now + sessionDuration : sessionStart.Value + sessionDuration;
    }

    private static DateTimeOffset CalculateWeeklyReset(DateTimeOffset now)
    {
        var daysUntilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0 && now.TimeOfDay > TimeSpan.Zero)
        {
            daysUntilMonday = 7;
        }

        return new DateTimeOffset(now.Date.AddDays(daysUntilMonday), TimeSpan.Zero);
    }

    public void Dispose()
    {
    }
}
