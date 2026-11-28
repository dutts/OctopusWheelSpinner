using OctopusWheelSpinner.Tests.Support;
using Xunit;

namespace OctopusWheelSpinner.Tests;

public sealed class SavingSessionTests(AppImageFixture fixture)
{
    private const string Query = "query { savingSessions";
    private const string EventMutation = "joinSavingSessionsEvent";
    private const string CampaignMutation = "joinSavingSessionsCampaign";

    private Task<AppHarness> StartAsync(Func<MockOctopus, Task> arrange) =>
        AppHarness.StartAsync(fixture, arrange, savingSessionCron: AppHarness.EverySecond);

    // Waits for more queries than have been seen, so "nothing happened" is asserted after several schedule ticks
    private static async Task WaitForMoreQueriesAsync(AppHarness app, int count = 3)
    {
        var seen = (await app.BackendRequestsAsync(Query)).Count;
        await AppHarness.WaitUntilAsync(async () => (await app.BackendRequestsAsync(Query)).Count >= seen + count,
            $"{count} more Saving Sessions queries");
    }

    private static Task WaitForAttemptsAsync(AppHarness app, int count = 1) =>
        AppHarness.WaitUntilAsync(async () => (await app.GetSavingSessionsAsync()).Attempts.Count >= count, "a recorded Saving Sessions attempt");

    private static Task WaitForNtfyAsync(AppHarness app, int count = 1) =>
        AppHarness.WaitUntilAsync(async () => (await app.NtfyRequestsAsync()).Count >= count, "the ntfy notification");

    [Fact]
    public async Task Upcoming_turn_down_event_is_joined_once_and_recorded()
    {
        await using var app = await StartAsync(o => o.StubJoinableEventAsync(157));

        await WaitForAttemptsAsync(app);
        await WaitForNtfyAsync(app);
        await WaitForMoreQueriesAsync(app);

        var mutation = Assert.Single(await app.BackendRequestsAsync(EventMutation));
        Assert.Contains(GraphQl.EventCode(157), mutation.Body);
        Assert.Contains(AppHarness.AccountNumber, mutation.Body);
        Assert.Equal("test-token", mutation.Header("Authorization"));
        Assert.Empty(await app.BackendRequestsAsync(CampaignMutation));

        var sessions = await app.GetSavingSessionsAsync();
        var attempt = Assert.Single(sessions.Attempts);
        Assert.True(attempt.Success);
        Assert.Equal(GraphQl.EventCode(157), attempt.EventCode);
        Assert.Equal("TURN_DOWN", attempt.EventType);
        Assert.Equal(136, attempt.RewardPerKwh);
        Assert.Equal(new SavingSessionSummaryDto(1, 1, 0), sessions.Summary);

        var ntfy = Assert.Single(await app.NtfyRequestsAsync());
        Assert.Equal("Octopus Saving Sessions joined", ntfy.Header("Title"));
        Assert.Equal("default", ntfy.Header("Priority"));
        Assert.Contains("Turn down Tue 1 Dec 17:00-18:00", ntfy.Body);
        Assert.Contains("136 points/kWh", ntfy.Body);
    }

    [Fact]
    public async Task Events_that_must_not_be_joined_are_left_alone()
    {
        string[] events =
        [
            GraphQl.SavingSessionEvent(1, status: "DONE"),
            GraphQl.SavingSessionEvent(2, status: "ONGOING"),
            GraphQl.SavingSessionEvent(3, eventType: "WEEKEND_HAPPY_HOUR"),
            GraphQl.SavingSessionEvent(4, devEvent: true),
            GraphQl.SavingSessionEvent(5)
        ];
        await using var app = await StartAsync(o => o.StubSavingSessionsAsync(GraphQl.SavingSessions(events, joinedEventIds: [5])));

        await WaitForMoreQueriesAsync(app);

        Assert.Empty(await app.BackendRequestsAsync(EventMutation));
        Assert.Empty((await app.GetSavingSessionsAsync()).Attempts);
        Assert.Empty(await app.NtfyRequestsAsync());
    }

    [Fact]
    public async Task Failed_join_is_recorded_once_and_not_retried()
    {
        // The query never reports the event as joined, so only the one-attempt-per-event record stops the retries
        await using var app = await StartAsync(async o =>
        {
            await o.StubSavingSessionsAsync(GraphQl.SavingSessions([GraphQl.SavingSessionEvent(157)]));
            await o.StubJoinEventAsync(GraphQl.Error("Event is full"));
        });

        await WaitForAttemptsAsync(app);
        await WaitForNtfyAsync(app);
        await WaitForMoreQueriesAsync(app, 4);

        Assert.Single(await app.BackendRequestsAsync(EventMutation));

        var sessions = await app.GetSavingSessionsAsync();
        var attempt = Assert.Single(sessions.Attempts);
        Assert.False(attempt.Success);
        Assert.Equal("Event is full", attempt.Error);
        Assert.Equal(new SavingSessionSummaryDto(1, 0, 1), sessions.Summary);

        var ntfy = Assert.Single(await app.NtfyRequestsAsync());
        Assert.Equal("Octopus Saving Sessions problem", ntfy.Header("Title"));
        Assert.Equal("high", ntfy.Header("Priority"));
        Assert.Contains("Event is full", ntfy.Body);
    }

    [Fact]
    public async Task Campaign_is_joined_with_the_meter_point_before_the_event()
    {
        await using var app = await StartAsync(o => o.StubJoinableCampaignAndEventAsync(157));

        await WaitForAttemptsAsync(app);
        await WaitForNtfyAsync(app, 2);
        await WaitForMoreQueriesAsync(app);

        var campaign = Assert.Single(await app.BackendRequestsAsync(CampaignMutation));
        Assert.Contains(GraphQl.Mpan, campaign.Body);
        Assert.Contains(AppHarness.AccountNumber, campaign.Body);
        var eventMutation = Assert.Single(await app.BackendRequestsAsync(EventMutation));
        Assert.Contains(GraphQl.EventCode(157), eventMutation.Body);

        Assert.True(Assert.Single((await app.GetSavingSessionsAsync()).Attempts).Success);

        var titles = (await app.NtfyRequestsAsync()).Select(r => r.Header("Title")).ToList();
        Assert.Equal(["Octopus Saving Sessions", "Octopus Saving Sessions joined"], titles);
    }

    [Fact]
    public async Task Account_that_is_not_eligible_does_nothing()
    {
        await using var app = await StartAsync(o => o.StubSavingSessionsAsync(
            GraphQl.SavingSessions([GraphQl.SavingSessionEvent(157)], hasJoinedCampaign: false, canJoinCampaign: false)));

        await WaitForMoreQueriesAsync(app);

        Assert.Empty(await app.BackendRequestsAsync(CampaignMutation));
        Assert.Empty(await app.BackendRequestsAsync(EventMutation));
        Assert.Empty((await app.GetSavingSessionsAsync()).Attempts);
        Assert.Empty(await app.NtfyRequestsAsync());
    }

    [Fact]
    public async Task Invalid_saving_session_cron_stops_the_app_at_startup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = AppHarness.CreateApp(fixture, network: null, AppHarness.Never, AppHarness.Never, "not-a-cron").Build();

        await app.StartAsync(ct);
        // A running container reports exit code 0, so wait for a non-zero one
        await AppHarness.WaitUntilAsync(async () => await app.GetExitCodeAsync(ct) != 0, "the app to exit with an error");

        var (stdout, stderr) = await app.GetLogsAsync(ct: ct);
        Assert.Contains("SAVING_SESSION_CRON", stdout + stderr);
    }
}
