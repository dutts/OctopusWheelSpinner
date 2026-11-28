using System.Globalization;
using Microsoft.Extensions.Logging;
using Quartz;

namespace OctopusWheelSpinner;

[DisallowConcurrentExecution]
public sealed class SavingSessionJob(
    OctopusClient client,
    SpinStore store,
    OctopusOptions options,
    Notifier notifier,
    ILogger<SavingSessionJob> logger) : IJob
{
    // Weekend happy hours are deliberately left out: booking one spends Octopus tokens
    private static readonly HashSet<string> JoinableTypes = ["TURN_DOWN", "TURN_UP"];

    private static readonly TimeZoneInfo? London =
        TimeZoneInfo.TryFindSystemTimeZoneById("Europe/London", out var zone) ? zone : null;

    // The last sign-up error notified, so a persistent failure notifies once rather than every run (jobs are created per run)
    private static string? _notifiedSignUpError;

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken ct)
    {
        try
        {
            var state = await client.GetSavingSessionsAsync(ct);
            if (state.Account is not { } account)
            {
                logger.LogInformation("Octopus returned no Saving Sessions data for the account");
                return;
            }

            if (!account.HasJoinedCampaign)
            {
                if (!account.CanJoinCampaign || account.MeterPoints.Count == 0)
                {
                    logger.LogInformation("The account is not eligible for Saving Sessions");
                    return;
                }

                var signUp = await client.JoinSavingSessionsCampaignAsync(account.MeterPoints[0], ct);
                if (!signUp.Success)
                {
                    logger.LogWarning("Saving Sessions sign-up failed: {Error}", signUp.Error);
                    if (signUp.Error != _notifiedSignUpError)
                    {
                        _notifiedSignUpError = signUp.Error;
                        await notifier.SendAsync("Octopus Saving Sessions problem", $"Sign-up failed ({signUp.Error})", "high", "warning", ct);
                    }
                    return;
                }
                _notifiedSignUpError = null;
                logger.LogInformation("Signed up to Saving Sessions");
                await notifier.SendAsync("Octopus Saving Sessions", "Signed up to Saving Sessions", "default", "electric_plug", ct);
            }

            var candidates = state.Events
                .Where(e => e.Status == "UPCOMING"
                            && JoinableTypes.Contains(e.EventType)
                            && !e.DevEvent
                            && !account.JoinedEventIds.Contains(e.Id)
                            && !store.HasSavingSessionAttempt(e.Code))
                .OrderBy(e => e.StartsAt)
                .ToList();
            if (candidates.Count == 0)
            {
                logger.LogInformation("No Saving Sessions events to join");
                return;
            }

            var lines = new List<string>();
            var anyFailed = false;
            foreach (var savingSession in candidates)
            {
                var result = await client.JoinSavingSessionsEventAsync(savingSession.Code, ct);
                store.RecordSavingSession(options.AccountNumber, savingSession, result);

                var description = Describe(savingSession);
                if (result.Success)
                {
                    logger.LogInformation("Joined Saving Sessions event {Code}: {Description}", savingSession.Code, description);
                    lines.Add(savingSession.EventType == "TURN_UP" && savingSession.RewardPerKwh == 0
                        ? description
                        : $"{description}: {savingSession.RewardPerKwh} points/kWh");
                }
                else
                {
                    anyFailed = true;
                    logger.LogWarning("Failed to join Saving Sessions event {Code}: {Error}", savingSession.Code, result.Error);
                    lines.Add($"{description} failed ({result.Error})");
                }
            }

            var body = string.Join("\n", lines);
            if (anyFailed)
                await notifier.SendAsync("Octopus Saving Sessions problem", body, "high", "warning", ct);
            else
                await notifier.SendAsync("Octopus Saving Sessions joined", body, "default", "electric_plug", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await notifier.SendAsync("Octopus Wheel Spinner error", ex.Message, "high", "x", ct);
            throw;
        }
    }

    // e.g. "Turn down Tue 2 Dec 17:00-18:00", in UK time (UTC, marked as such, if the time zone isn't available)
    private static string Describe(SavingSessionEvent savingSession)
    {
        var starts = London is null ? savingSession.StartsAt.ToUniversalTime() : TimeZoneInfo.ConvertTime(savingSession.StartsAt, London);
        var ends = London is null ? savingSession.EndsAt.ToUniversalTime() : TimeZoneInfo.ConvertTime(savingSession.EndsAt, London);
        var type = savingSession.EventType.Replace('_', ' ').ToLowerInvariant();
        type = char.ToUpperInvariant(type[0]) + type[1..];
        var suffix = London is null ? " UTC" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{type} {starts:ddd d MMM HH:mm}-{ends:HH:mm}{suffix}");
    }
}
