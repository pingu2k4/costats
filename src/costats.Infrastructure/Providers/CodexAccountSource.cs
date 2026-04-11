using System.Linq;
using costats.Application.Pulse;
using costats.Core.Pulse;
using costats.Infrastructure.Expense;
using costats.Infrastructure.Usage;
using static costats.Core.Pulse.UsageFormatter;

namespace costats.Infrastructure.Providers;

public sealed class CodexAccountSource : ISignalSource, IDisposable
{
    private static readonly TimeSpan DefaultSessionDuration = TimeSpan.FromHours(3);
    private static readonly TimeSpan DefaultWeekDuration = TimeSpan.FromDays(7);

    private readonly string _accountName;
    private readonly string _authFilePath;
    private readonly string? _logRoot;
    private readonly UsageLogScanner _scanner = new();
    private readonly CodexOAuthUsageFetcher _oauthFetcher;
    private readonly ExpenseAnalyzer _expenseAnalyzer = new();

    public CodexAccountSource(string accountName, string authFilePath)
    {
        _accountName = string.IsNullOrWhiteSpace(accountName) ? "Codex" : accountName.Trim();
        _authFilePath = authFilePath;
        _oauthFetcher = new CodexOAuthUsageFetcher(authFilePath);

        var directory = Path.GetDirectoryName(authFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            var sessionsDir = Path.Combine(directory, "sessions");
            if (Directory.Exists(sessionsDir))
            {
                _logRoot = directory;
            }
        }
    }

    public ProviderProfile Profile => new(
        $"codex:{Sanitize(_accountName)}",
        $"Codex ({_accountName})",
        "#58E6C5");

    public async Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var oauthTask = _oauthFetcher.FetchAsync(cancellationToken);

        UsageLogResult logResult;
        ConsumptionDigest? consumption;

        if (_logRoot is not null)
        {
            logResult = await _scanner.ScanCodexAsync(_logRoot, cancellationToken).ConfigureAwait(false);
            consumption = await SafeAnalyzeExpenseAsync(_logRoot, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            logResult = new UsageLogResult(0, 0, null, null, null);
            consumption = null;
        }

        var oauthResult = await oauthTask.ConfigureAwait(false);
        if (oauthResult is null && logResult.SessionTokens == 0 && logResult.WeekTokens == 0)
        {
            return new ProviderReading(
                Usage: null,
                Identity: new IdentityCard(Profile.ProviderId, Profile.DisplayName, null, null, "Pro", "OAuth"),
                StatusSummary: $"No Codex usage data for {_accountName}",
                CapturedAt: now,
                Confidence: ReadingConfidence.Low,
                Source: ReadingSource.LocalLog);
        }

        var sessionUsedPercent = oauthResult?.PrimaryUsedPercent;
        var weeklyUsedPercent = oauthResult?.SecondaryUsedPercent;

        var sessionDuration = oauthResult?.PrimaryWindowSeconds is not null
            ? TimeSpan.FromSeconds(oauthResult.PrimaryWindowSeconds.Value)
            : DefaultSessionDuration;

        var weekDuration = oauthResult?.SecondaryWindowSeconds is not null
            ? TimeSpan.FromSeconds(oauthResult.SecondaryWindowSeconds.Value)
            : DefaultWeekDuration;

        var sessionResetsAt = oauthResult?.PrimaryResetsAt ?? CalculateSessionReset(logResult.SessionStart, now, sessionDuration);
        var weeklyResetsAt = oauthResult?.SecondaryResetsAt ?? CalculateWeeklyReset(now);

        long? sessionUsed = sessionUsedPercent is not null
            ? (long)Math.Round(sessionUsedPercent.Value)
            : logResult.SessionTokens > 0 ? logResult.SessionTokens : null;
        long? sessionLimit = sessionUsedPercent is not null ? 100 : null;

        long? weekUsed = weeklyUsedPercent is not null
            ? (long)Math.Round(weeklyUsedPercent.Value)
            : logResult.WeekTokens > 0 ? logResult.WeekTokens : null;
        long? weekLimit = weeklyUsedPercent is not null ? 100 : null;

        MonetaryBucket? spendingBucket = null;
        if (oauthResult is { HasCredits: true, CreditBalance: not null } && oauthResult.CreditBalance.Value > 0)
        {
            spendingBucket = MonetaryBucket.ForPrepaidBalance((decimal)oauthResult.CreditBalance.Value);
        }

        var usage = new UsagePulse(
            ProviderId: Profile.ProviderId,
            CapturedAt: oauthResult?.FetchedAt ?? logResult.LatestTimestamp ?? now,
            SessionUsed: sessionUsed,
            SessionLimit: sessionLimit,
            WeekUsed: weekUsed,
            WeekLimit: weekLimit,
            SpendingBucket: spendingBucket,
            Consumption: consumption,
            SessionWindow: new QuotaWindow(sessionDuration, sessionResetsAt),
            WeekWindow: new QuotaWindow(weekDuration, weeklyResetsAt));

        var planText = FormatPlanText(oauthResult?.PlanType);
        var statusSummary = oauthResult is not null
            ? $"Updated {FormatRelativeTime(oauthResult.FetchedAt, now)}"
            : $"Updated {FormatRelativeTime(logResult.LatestTimestamp ?? now, now)}";

        return new ProviderReading(
            Usage: usage,
            Identity: new IdentityCard(Profile.ProviderId, Profile.DisplayName, null, null, planText, "OAuth"),
            StatusSummary: statusSummary,
            CapturedAt: usage.CapturedAt,
            Confidence: oauthResult is not null ? ReadingConfidence.High : ReadingConfidence.Medium,
            Source: oauthResult is not null ? ReadingSource.Api : ReadingSource.LocalLog);
    }

    private static string FormatPlanText(string? planType)
    {
        if (string.IsNullOrWhiteSpace(planType))
        {
            return "Pro";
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

    private static string Sanitize(string input)
    {
        var normalized = new string(input
            .Trim()
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray());

        return string.Join("-", normalized.Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<ConsumptionDigest?> SafeAnalyzeExpenseAsync(string logRoot, CancellationToken cancellationToken)
    {
        try
        {
            return await _expenseAnalyzer.AnalyzeCodexAsync(Path.Combine(logRoot, "sessions"), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _oauthFetcher.Dispose();
    }
}
