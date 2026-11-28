using System.Net;
using OctopusWheelSpinner.Tests.Support;
using Xunit;

namespace OctopusWheelSpinner.Tests;

public sealed class HappyHourTests(AppImageFixture fixture)
{
    private const string BookMutation = "bookSavingSessionsWeekendHappyHourEvent";
    private const string CancelMutation = "cancelSavingSessionsWeekendHappyHourBooking";
    private static readonly (string, string) CsrfHeader = ("X-Requested-With", "OctopusWheelSpinner");

    private static string BookingPath(int id) => $"/happy-hours/{GraphQl.EventCode(id)}/booking";

    private Task<AppHarness> StartAsync(string[] events, int[]? joined = null, int tokenBalance = 5, Func<MockOctopus, Task>? more = null) =>
        AppHarness.StartAsync(fixture, async o =>
        {
            await o.StubSavingSessionsAsync(GraphQl.SavingSessions(events, joinedEventIds: joined, tokenBalance: tokenBalance));
            if (more is not null) await more(o);
        });

    [Fact]
    public async Task Lists_only_upcoming_and_ongoing_non_dev_happy_hours_with_balance_capacity_and_booked_state()
    {
        string[] events =
        [
            GraphQl.HappyHour(12, 12, capacity: "FULL"),
            GraphQl.HappyHour(10, 10, capacity: "LOW"),
            GraphQl.HappyHour(11, 11, status: "ONGOING", capacity: null),
            GraphQl.HappyHour(9, 9, status: "DONE"),
            GraphQl.HappyHour(13, 13, devEvent: true),
            GraphQl.SavingSessionEvent(14),
            GraphQl.HappyHour(15, 15, tokenCost: null, capacity: "AVAILABLE")
        ];
        await using var app = await StartAsync(events, joined: [10], tokenBalance: 7);

        var happyHours = await app.GetHappyHoursAsync();

        Assert.Equal(7, happyHours.TokenBalance);
        Assert.Equal([GraphQl.EventCode(10), GraphQl.EventCode(11), GraphQl.EventCode(12), GraphQl.EventCode(15)], happyHours.Slots.Select(s => s.Code));
        var low = happyHours.Slots[0];
        Assert.Equal(new HappyHourSlotDto(GraphQl.EventCode(10), DateTimeOffset.Parse("2026-11-29T10:00:00+00:00"),
            DateTimeOffset.Parse("2026-11-29T11:00:00+00:00"), "UPCOMING", 2, "LOW", true), low);
        Assert.Equal("ONGOING", happyHours.Slots[1].Status);
        Assert.Null(happyHours.Slots[1].Capacity);
        Assert.False(happyHours.Slots[1].Booked);
        Assert.Equal("FULL", happyHours.Slots[2].Capacity);
        Assert.Null(happyHours.Slots[3].TokenCost);
    }

    [Fact]
    public async Task Octopus_failure_listing_is_a_bad_gateway_problem()
    {
        await using var app = await AppHarness.StartAsync(fixture, o => o.StubSavingSessionsAsync(GraphQl.Error("Octopus is down")));

        using var response = await app.GetRawAsync("/happy-hours");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("Octopus is down", (await AppHarness.ReadAsync<ProblemDto>(response)).Detail);
    }

    [Fact]
    public async Task Booking_sends_the_mutation_and_a_notification()
    {
        await using var app = await StartAsync([GraphQl.HappyHour(10, 9)], more: o => o.StubBookHappyHourAsync(GraphQl.BookHappyHour()));

        using var response = await app.SendRawAsync(HttpMethod.Post, BookingPath(10), CsrfHeader, ("Origin", app.Origin), ("Remote-User", "tester"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new HappyHourBookingDto(GraphQl.EventCode(10), true), await AppHarness.ReadAsync<HappyHourBookingDto>(response));
        var mutation = Assert.Single(await app.BackendRequestsAsync(BookMutation));
        Assert.Contains(GraphQl.EventCode(10), mutation.Body);
        Assert.Contains(AppHarness.AccountNumber, mutation.Body);
        Assert.Equal("test-token", mutation.Header("Authorization"));
        Assert.Empty(await app.BackendRequestsAsync(CancelMutation));

        var ntfy = Assert.Single(await app.NtfyRequestsAsync());
        Assert.Equal("Octopus Happy Hour booked", ntfy.Header("Title"));
        Assert.Equal("default", ntfy.Header("Priority"));
        Assert.Equal("Sun 29 Nov 09:00-10:00, 2 tokens", ntfy.Body);
    }

    [Fact]
    public async Task Cancelling_sends_the_mutation_and_a_notification()
    {
        await using var app = await StartAsync([GraphQl.HappyHour(10, 9)], joined: [10], more: o => o.StubCancelHappyHourAsync(GraphQl.CancelHappyHour()));

        using var response = await app.SendRawAsync(HttpMethod.Delete, BookingPath(10), CsrfHeader);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new HappyHourBookingDto(GraphQl.EventCode(10), false), await AppHarness.ReadAsync<HappyHourBookingDto>(response));
        var mutation = Assert.Single(await app.BackendRequestsAsync(CancelMutation));
        Assert.Contains(GraphQl.EventCode(10), mutation.Body);
        Assert.Contains(AppHarness.AccountNumber, mutation.Body);
        Assert.Equal("test-token", mutation.Header("Authorization"));
        Assert.Empty(await app.BackendRequestsAsync(BookMutation));

        var ntfy = Assert.Single(await app.NtfyRequestsAsync());
        Assert.Equal("Octopus Happy Hour cancelled", ntfy.Header("Title"));
        Assert.Equal("Sun 29 Nov 09:00-10:00, 2 tokens", ntfy.Body);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task Write_without_the_custom_header_is_forbidden_and_sends_no_mutation(string method)
    {
        await using var app = await StartAsync([GraphQl.HappyHour(10, 9)], more: async o =>
        {
            await o.StubBookHappyHourAsync(GraphQl.BookHappyHour());
            await o.StubCancelHappyHourAsync(GraphQl.CancelHappyHour());
        });

        using var response = await app.SendRawAsync(new HttpMethod(method), BookingPath(10));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertNoMutationOrNotificationAsync(app);
    }

    [Fact]
    public async Task Write_with_a_foreign_origin_is_forbidden_and_sends_no_mutation()
    {
        await using var app = await StartAsync([GraphQl.HappyHour(10, 9)], more: o => o.StubBookHappyHourAsync(GraphQl.BookHappyHour()));

        using var response = await app.SendRawAsync(HttpMethod.Post, BookingPath(10), CsrfHeader, ("Origin", "https://evil.example"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertNoMutationOrNotificationAsync(app);
    }

    [Theory]
    [InlineData("EVENT_999_011226")] // well-formed but not listed
    [InlineData("EVENT_14_011226")] // listed, but a turn down event
    [InlineData("EVENT_13_011226")] // listed, but a dev event
    [InlineData("EVENT_9_011226")] // listed, but already done
    [InlineData("event_10_011226")] // lower case
    [InlineData("EVENT_10%22%20x")] // would break out of the GraphQL string
    [InlineData("EVENT_10_011226_0123456789012345678901234567890123456789012345678901234567")] // over 64 characters
    public async Task Unknown_or_malformed_code_is_not_found_and_sends_no_mutation(string code)
    {
        string[] events =
        [
            GraphQl.HappyHour(10, 9), GraphQl.HappyHour(9, 8, status: "DONE"), GraphQl.HappyHour(13, 13, devEvent: true), GraphQl.SavingSessionEvent(14)
        ];
        await using var app = await StartAsync(events, more: async o =>
        {
            await o.StubBookHappyHourAsync(GraphQl.BookHappyHour());
            await o.StubCancelHappyHourAsync(GraphQl.CancelHappyHour());
        });

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete })
        {
            using var response = await app.SendRawAsync(method, $"/happy-hours/{code}/booking", CsrfHeader);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        await AssertNoMutationOrNotificationAsync(app);
    }

    [Fact]
    public async Task Octopus_refusing_a_booking_is_a_conflict_with_its_message_and_a_high_priority_notification()
    {
        await using var app = await StartAsync([GraphQl.HappyHour(10, 9)], more: o => o.StubBookHappyHourAsync(GraphQl.Error("Not enough tokens")));

        using var response = await app.SendRawAsync(HttpMethod.Post, BookingPath(10), CsrfHeader);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Not enough tokens", (await AppHarness.ReadAsync<ProblemDto>(response)).Detail);
        Assert.Single(await app.BackendRequestsAsync(BookMutation));

        var ntfy = Assert.Single(await app.NtfyRequestsAsync());
        Assert.Equal("Octopus Happy Hour booking failed", ntfy.Header("Title"));
        Assert.Equal("high", ntfy.Header("Priority"));
        Assert.Contains("Not enough tokens", ntfy.Body);
    }

    private static async Task AssertNoMutationOrNotificationAsync(AppHarness app)
    {
        Assert.Empty(await app.BackendRequestsAsync(BookMutation));
        Assert.Empty(await app.BackendRequestsAsync(CancelMutation));
        Assert.Empty(await app.NtfyRequestsAsync());
    }
}
