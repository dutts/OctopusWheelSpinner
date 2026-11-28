using System.ComponentModel;
using System.Text.RegularExpressions;

namespace OctopusWheelSpinner;

public sealed record HappyHourSlot(
    string Code, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Status, int? TokenCost, string? Capacity, bool Booked);

public sealed record HappyHoursResponse(int? TokenBalance, List<HappyHourSlot> Slots);

public sealed record HappyHourBookingResponse(string Code, bool Booked);

/// <summary>
/// Manual Weekend Happy Hour listing, booking and cancellation. Booking spends Octopus tokens, so this is the only
/// place the app writes, and only when asked to over HTTP: the Saving Sessions job never books them.
/// </summary>
public static class HappyHours
{
    private const string EventType = "WEEKEND_HAPPY_HOUR";

    // Codes are interpolated into GraphQL documents, so only this shape is let through (and only if Octopus lists it)
    private static readonly Regex CodePattern = new("^[A-Z0-9_]{1,64}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static WebApplication MapHappyHours(this WebApplication app)
    {
        app.MapGet("/happy-hours", async (OctopusClient client, CancellationToken ct) =>
            {
                try
                {
                    return Results.Ok(ToResponse(await client.GetSavingSessionsAsync(ct)));
                }
                catch (Exception ex) when (ex is OctopusApiException or HttpRequestException)
                {
                    return OctopusFailure(ex);
                }
            })
            .WithTags("Happy Hours")
            .WithSummary("Weekend Happy Hour slots")
            .WithDescription(
                "Returns the upcoming and ongoing Weekend Happy Hour slots, soonest first, and the account's token balance. " +
                "`tokenCost` and `capacity` (`AVAILABLE`, `LOW` or `FULL`) are Octopus's own values and may be null. " +
                "`booked` is true when the slot is among the events the account has joined. `tokenBalance` is null, and " +
                "`booked` false, if Octopus returns no Saving Sessions data for the account. Queries Octopus on every request.")
            .Produces<HappyHoursResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway);

        app.MapPost("/happy-hours/{code}/booking", (
                [Description("The slot's `code`, from `GET /happy-hours`")] string code,
                HttpContext http, OctopusClient client, Notifier notifier, ILogger<HappyHourLog> logger, CancellationToken ct) =>
                ChangeBookingAsync(book: true, code, http, client, notifier, logger, ct))
            .AddEndpointFilter<SameOriginFilter>()
            .WithTags("Happy Hours")
            .WithSummary("Book a Weekend Happy Hour")
            .WithDescription(
                "**Spends tokens.** Books the slot with Octopus and sends an ntfy notification. The request must carry the " +
                "header `X-Requested-With: OctopusWheelSpinner`, and any `Origin` header must match the host. An unknown or " +
                "malformed `code` returns 404 without contacting Octopus to book. If Octopus refuses (not enough tokens, " +
                "slot full, and so on) the response is 409 and its `detail` is Octopus's message.")
            .Produces<HappyHourBookingResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        app.MapDelete("/happy-hours/{code}/booking", (
                [Description("The slot's `code`, from `GET /happy-hours`")] string code,
                HttpContext http, OctopusClient client, Notifier notifier, ILogger<HappyHourLog> logger, CancellationToken ct) =>
                ChangeBookingAsync(book: false, code, http, client, notifier, logger, ct))
            .AddEndpointFilter<SameOriginFilter>()
            .WithTags("Happy Hours")
            .WithSummary("Cancel a Weekend Happy Hour booking")
            .WithDescription(
                "Cancels the booking with Octopus and sends an ntfy notification. Octopus does not allow cancelling shortly " +
                "before the slot starts; that is a 409 whose `detail` is Octopus's message. The CSRF header, `code` " +
                "validation and error responses are as for booking.")
            .Produces<HappyHourBookingResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        return app;
    }

    private static HappyHoursResponse ToResponse(SavingSessionsState state)
    {
        var booked = state.Account?.JoinedEventIds ?? [];
        var slots = Slots(state)
            .Select(e => new HappyHourSlot(
                e.Code, e.StartsAt, e.EndsAt, e.Status, e.TokenCost, e.CapacityStatus,
                // ASSUMPTION (unverified without an authenticated account): a booked Happy Hour appears in
                // account.joinedEvents with its eventId, the same as a joined turn down or turn up event
                booked.Contains(e.Id)))
            .ToList();
        return new HappyHoursResponse(state.Account?.TokenBalance, slots);
    }

    private static IEnumerable<SavingSessionEvent> Slots(SavingSessionsState state) =>
        state.Events
            .Where(e => e.EventType == EventType && e.Status is "UPCOMING" or "ONGOING" && !e.DevEvent)
            .OrderBy(e => e.StartsAt);

    private static async Task<IResult> ChangeBookingAsync(
        bool book, string code, HttpContext http, OctopusClient client, Notifier notifier, ILogger<HappyHourLog> logger, CancellationToken ct)
    {
        var action = book ? "book" : "cancel";
        var user = http.Request.Headers["Remote-User"].FirstOrDefault();
        if (!CodePattern.IsMatch(code))
            return NotFound();

        SavingSessionEvent? slot;
        try
        {
            slot = Slots(await client.GetSavingSessionsAsync(ct)).FirstOrDefault(e => e.Code == code);
        }
        catch (Exception ex) when (ex is OctopusApiException or HttpRequestException)
        {
            logger.LogWarning("Happy Hour {Action} of {Code} by {User} failed looking up the slots: {Error}", action, code, user, ex.Message);
            return OctopusFailure(ex);
        }
        if (slot is null)
        {
            logger.LogInformation("Happy Hour {Action} of {Code} by {User} rejected: no such slot", action, code, user);
            return NotFound();
        }

        var result = book ? await client.BookHappyHourAsync(code, ct) : await client.CancelHappyHourAsync(code, ct);

        var description = UkTime.Range(slot.StartsAt, slot.EndsAt)
                          + (slot.TokenCost is { } cost ? $", {cost} token{(cost == 1 ? "" : "s")}" : "");
        if (result.Success)
        {
            logger.LogInformation("Happy Hour {Action} of {Code} by {User} succeeded: {Description}", action, code, user, description);
            await notifier.SendAsync(book ? "Octopus Happy Hour booked" : "Octopus Happy Hour cancelled", description, "default", "zap", ct);
            return Results.Ok(new HappyHourBookingResponse(code, book));
        }

        logger.LogWarning("Happy Hour {Action} of {Code} by {User} failed: {Error}", action, code, user, result.Error);
        await notifier.SendAsync(
            book ? "Octopus Happy Hour booking failed" : "Octopus Happy Hour cancellation failed",
            $"{description}: {result.Error}", "high", "warning", ct);
        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict, title: $"Could not {action} the Happy Hour", detail: result.Error);
    }

    private static IResult NotFound() =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such Happy Hour", detail: "No upcoming Happy Hour slot has that code.");

    private static IResult OctopusFailure(Exception ex) =>
        Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Octopus request failed", detail: ex.Message);
}

/// <summary>The logger category for the Happy Hour endpoints.</summary>
public sealed class HappyHourLog;

/// <summary>
/// CSRF guard for the endpoints that spend tokens. A custom request header can't be sent cross-site without a CORS
/// preflight, which this app never answers, and an <c>Origin</c> header, if the browser sent one, must be this host.
/// </summary>
public sealed class SameOriginFilter : IEndpointFilter
{
    public const string HeaderName = "X-Requested-With";
    public const string HeaderValue = "OctopusWheelSpinner";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        if (request.Headers[HeaderName] != HeaderValue)
            return Forbidden($"The {HeaderName}: {HeaderValue} header is required.");

        if (request.Headers.Origin.FirstOrDefault() is { } origin
            && !(Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                 && string.Equals(uri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)))
            return Forbidden("The request's Origin does not match this host.");

        return await next(context);
    }

    private static IResult Forbidden(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden", detail: detail);
}
