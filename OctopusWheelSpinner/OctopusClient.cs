using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OctopusWheelSpinner;

public enum FuelType { Electricity, Gas }

public sealed record SpinResult(bool Success, int? Points, string? Error);

public sealed record ScratchcardSession(Guid ExternalReference, DateTimeOffset StartsAt, DateTimeOffset EndsAt);

// AlreadyScratched is only meaningful when Session is not null
public sealed record ActiveScratchcard(ScratchcardSession? Session, bool AlreadyScratched);

// Status is the raw ScratchcardStatus enum name, e.g. DID_NOT_WIN or PRIZE_NOT_YET_CLAIMED
public sealed record ScratchResult(bool Success, string? Status, string? Prize, string? Error);

// EventType is the raw eventType enum name (TURN_DOWN, TURN_UP or WEEKEND_HAPPY_HOUR), Status is UPCOMING, ONGOING or DONE.
// TokenCost is only set for events that cost tokens (weekend happy hours). CapacityStatus is AVAILABLE, LOW or FULL, or null if unreported
public sealed record SavingSessionEvent(
    int Id, string Code, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Status, string EventType, int RewardPerKwh, bool DevEvent,
    int? TokenCost, string? CapacityStatus);

// TokenBalance is null when Octopus doesn't report one
public sealed record SavingSessionsAccount(
    bool HasJoinedCampaign, bool CanJoinCampaign, List<string> MeterPoints, HashSet<int> JoinedEventIds, int? TokenBalance);

// Account is null when Octopus returns no Saving Sessions data for the account
public sealed record SavingSessionsState(SavingSessionsAccount? Account, List<SavingSessionEvent> Events);

public sealed record SavingSessionJoinResult(bool Success, string? Error);

// Unknown means not checked yet. The rest are ordered from best to worst: a check across several hosts reports the worst
public enum Connectivity
{
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("reachable")] Reachable,
    [JsonStringEnumMemberName("slow")] Slow,
    [JsonStringEnumMemberName("unreachable")] Unreachable
}

public sealed record ConnectivityCheck(Connectivity Status, string? Error);

public sealed class OctopusClient(HttpClient http, OctopusOptions options)
{
    // Octopus's gateway rejects requests with no User-Agent (HTTP 403)
    public const string UserAgent = "OctopusWheelSpinner/1.0";

    private static readonly TimeSpan ProbeConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProbeResponseTimeout = TimeSpan.FromSeconds(10);

    // The probe has its own handler with a connect timeout (TCP and TLS) shorter than the overall timeout, so a host
    // that can't be connected to fails first, and the overall timeout only fires for a connected but slow response
    private static readonly HttpClient ProbeHttp =
        new(new SocketsHttpHandler { ConnectTimeout = ProbeConnectTimeout, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            DefaultRequestHeaders = { { "User-Agent", UserAgent } }
        };

    // Shared by every instance: the typed client is created per job run and per HTTP request, and without this each
    // status page refresh would exchange the API key for a new token. One account per process, so static is enough
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static string? _token;
    private static DateTimeOffset _tokenExpiry;

    public async Task<int> GetSpinsAllowedAsync(FuelType fuel, CancellationToken ct)
    {
        var data = await SendAsync($$"""
            query { wheelOfFortuneSpinsAllowed(fuelType: {{fuel.ToString().ToUpperInvariant()}}, accountNumber: "{{options.AccountNumber}}") { spinsAllowed } }
            """, ct);
        return data["wheelOfFortuneSpinsAllowed"]?["spinsAllowed"]?.GetValue<int>() ?? 0;
    }

    public async Task<SpinResult> SpinAsync(FuelType fuel, CancellationToken ct)
    {
        try
        {
            var data = await SendAsync($$"""
                mutation { spinWheelOfFortune(input: { accountNumber: "{{options.AccountNumber}}", fuelType: {{fuel.ToString().ToUpperInvariant()}} }) { prize { value } } }
                """, ct);
            var value = data["spinWheelOfFortune"]?["prize"]?["value"]?.GetValue<int>();
            return value is null ? new SpinResult(false, null, "No prize in response") : new SpinResult(true, value, null);
        }
        catch (OctopusApiException ex)
        {
            return new SpinResult(false, null, ex.Message);
        }
    }

    public async Task<ActiveScratchcard> GetActiveScratchcardAsync(CancellationToken ct)
    {
        var data = await SendAsync($$"""
            query { octoplusActiveScratchcardData(accountNumber: "{{options.AccountNumber}}") { activeSession { externalReference startsAt endsAt } scratchcard {{{ScratchcardFields}}} } }
            """, ct);
        var node = data["octoplusActiveScratchcardData"];
        if (node?["activeSession"] is not { } session) return new ActiveScratchcard(null, false);

        return new ActiveScratchcard(
            new ScratchcardSession(
                Guid.Parse(session["externalReference"]!.GetValue<string>()),
                session["startsAt"]!.GetValue<DateTimeOffset>(),
                session["endsAt"]!.GetValue<DateTimeOffset>()),
            node["scratchcard"] is not null);
    }

    // Scratches only: a won offer still has to be claimed in the Octopus app
    public async Task<ScratchResult> ScratchAsync(Guid sessionReference, CancellationToken ct)
    {
        try
        {
            var data = await SendAsync($$"""
                mutation { scratchOctoplusScratchcard(input: { accountNumber: "{{options.AccountNumber}}", scratchcardSessionExternalReference: "{{sessionReference}}" }) { scratchcard {{{ScratchcardFields}}} } }
                """, ct);
            return data["scratchOctoplusScratchcard"]?["scratchcard"] is { } card
                ? new ScratchResult(true, card["status"]?.GetValue<string>(), DescribePrize(card["prize"]), null)
                : new ScratchResult(false, null, null, "No scratchcard in response");
        }
        catch (OctopusApiException ex)
        {
            return new ScratchResult(false, null, null, ex.Message);
        }
    }

    public async Task<SavingSessionsState> GetSavingSessionsAsync(CancellationToken ct)
    {
        var data = await SendAsync($$"""
            query { savingSessions { account(accountNumber: "{{options.AccountNumber}}") { hasJoinedCampaign canJoinCampaign eligibleMeterPoints { mpan } tokenBalance joinedEvents { eventId } } events { id code startAt endAt status eventType rewardPerKwhInOctoPoints tokenCost capacityStatus devEvent } } }
            """, ct);
        var node = data["savingSessions"];

        var account = node?["account"] is { } a
            ? new SavingSessionsAccount(
                a["hasJoinedCampaign"]?.GetValue<bool>() ?? false,
                a["canJoinCampaign"]?.GetValue<bool>() ?? false,
                (a["eligibleMeterPoints"]?.AsArray() ?? []).Select(m => m?["mpan"]?.GetValue<string>()).OfType<string>().ToList(),
                (a["joinedEvents"]?.AsArray() ?? []).Select(e => e?["eventId"]?.GetValue<int>()).OfType<int>().ToHashSet(),
                a["tokenBalance"]?.GetValue<int>())
            : null;

        var events = new List<SavingSessionEvent>();
        foreach (var e in node?["events"]?.AsArray() ?? [])
        {
            if (e is null) continue;
            events.Add(new SavingSessionEvent(
                e["id"]!.GetValue<int>(),
                e["code"]!.GetValue<string>(),
                e["startAt"]!.GetValue<DateTimeOffset>(),
                e["endAt"]!.GetValue<DateTimeOffset>(),
                e["status"]!.GetValue<string>(),
                e["eventType"]!.GetValue<string>(),
                e["rewardPerKwhInOctoPoints"]?.GetValue<int>() ?? 0,
                e["devEvent"]?.GetValue<bool>() ?? false,
                e["tokenCost"]?.GetValue<int>(),
                e["capacityStatus"]?.GetValue<string>()));
        }
        return new SavingSessionsState(account, events);
    }

    public async Task<SavingSessionJoinResult> JoinSavingSessionsCampaignAsync(string mpan, CancellationToken ct)
    {
        try
        {
            await SendAsync($$"""
                mutation { joinSavingSessionsCampaign(input: { accountNumber: "{{options.AccountNumber}}", mpan: "{{mpan}}" }) { account { number } } }
                """, ct);
            return new SavingSessionJoinResult(true, null);
        }
        catch (OctopusApiException ex)
        {
            return new SavingSessionJoinResult(false, ex.Message);
        }
    }

    public async Task<SavingSessionJoinResult> JoinSavingSessionsEventAsync(string eventCode, CancellationToken ct)
    {
        try
        {
            await SendAsync($$"""
                mutation { joinSavingSessionsEvent(input: { accountNumber: "{{options.AccountNumber}}", eventCode: "{{eventCode}}" }) { joinedEvent { eventId } } }
                """, ct);
            return new SavingSessionJoinResult(true, null);
        }
        catch (OctopusApiException ex)
        {
            return new SavingSessionJoinResult(false, ex.Message);
        }
    }

    // Weekend happy hours cost tokens, so these are only ever called from the manual endpoints, never from a job.
    // The caller must have checked eventCode against the codes Octopus returned: it is interpolated into the document
    public async Task<SavingSessionJoinResult> BookHappyHourAsync(string eventCode, CancellationToken ct)
    {
        try
        {
            // __typename rather than a field: the booked event's type has no `code`
            await SendAsync($$"""
                mutation { bookSavingSessionsWeekendHappyHourEvent(input: { accountNumber: "{{options.AccountNumber}}", eventCode: "{{eventCode}}" }) { bookedEvent { __typename } } }
                """, ct);
            return new SavingSessionJoinResult(true, null);
        }
        catch (OctopusApiException ex)
        {
            return new SavingSessionJoinResult(false, ex.Message);
        }
    }

    public async Task<SavingSessionJoinResult> CancelHappyHourAsync(string eventCode, CancellationToken ct)
    {
        try
        {
            await SendAsync($$"""
                mutation { cancelSavingSessionsWeekendHappyHourBooking(input: { accountNumber: "{{options.AccountNumber}}", eventCode: "{{eventCode}}" }) { accountNumber } }
                """, ct);
            return new SavingSessionJoinResult(true, null);
        }
        catch (OctopusApiException ex)
        {
            return new SavingSessionJoinResult(false, ex.Message);
        }
    }

    private const string ScratchcardFields =
        "externalReference status prize { __typename ... on OctoplusOfferType { slug name } ... on StampsAwardedType { totalStampsAwarded } }";

    private static string? DescribePrize(JsonNode? prize) => prize?["__typename"]?.GetValue<string>() switch
    {
        "OctoplusOfferType" => prize["name"]?.GetValue<string>(),
        "StampsAwardedType" => prize["totalStampsAwarded"]?.GetValue<int>() switch
        {
            null => null,
            1 => "1 stamp",
            var n => $"{n} stamps"
        },
        _ => null
    };

    /// <summary>
    /// Connectivity probe only: sends an unauthenticated <c>{ __typename }</c> query to each endpoint.
    /// Uses no credentials and has no side effects.
    /// </summary>
    public static async Task<ConnectivityCheck> CheckConnectivityAsync(OctopusOptions options, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeResponseTimeout);

        var checks = new[] { options.TokenUrl, options.BackendUrl }.Select(async url =>
        {
            var host = url.Host;
            try
            {
                using var response = await ProbeHttp.PostAsJsonAsync(url, new { query = "{ __typename }" }, timeout.Token);
                return response.IsSuccessStatusCode
                    ? new ConnectivityCheck(Connectivity.Reachable, null)
                    : new ConnectivityCheck(Connectivity.Unreachable, $"{host}: HTTP {(int)response.StatusCode}");
            }
            // Our own timeout fired, so the connection was made (a connect timeout would have fired first)
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return new ConnectivityCheck(Connectivity.Slow, $"{host}: no response within {ProbeResponseTimeout.TotalSeconds:0}s");
            }
            // The handler's connect timeout throws TaskCanceledException wrapping a TimeoutException
            catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
            {
                return new ConnectivityCheck(Connectivity.Unreachable, $"{host}: no connection within {ProbeConnectTimeout.TotalSeconds:0}s");
            }
            // The type name alone doesn't say whether it was DNS, TLS or a dropped connection. HttpRequestError is often
            // Unknown for a dropped one, so the underlying socket error (or exception type) is included too
            catch (HttpRequestException ex)
            {
                var cause = ex.GetBaseException() is SocketException socket ? socket.SocketErrorCode.ToString() : ex.GetBaseException().GetType().Name;
                return new ConnectivityCheck(Connectivity.Unreachable, $"{host}: {nameof(HttpRequestException)} ({ex.HttpRequestError}, {cause})");
            }
            catch (OperationCanceledException ex)
            {
                return new ConnectivityCheck(Connectivity.Unreachable, $"{host}: {ex.GetType().Name}");
            }
        });

        var results = await Task.WhenAll(checks);
        var errors = results.Select(r => r.Error).OfType<string>().ToList();
        return new ConnectivityCheck(results.Max(r => r.Status), errors.Count > 0 ? string.Join("; ", errors) : null);
    }

    private async Task<string> EnsureTokenAsync(CancellationToken ct)
    {
        await TokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && _tokenExpiry > DateTimeOffset.UtcNow.AddMinutes(5)) return _token;

            var query = $$"""mutation { obtainKrakenToken(input: { APIKey: "{{options.ApiKey}}" }) { token payload } }""";
            var data = await PostAsync(options.TokenUrl, query, token: null, ct);
            var token = data["obtainKrakenToken"]?["token"]?.GetValue<string>()
                        ?? throw new OctopusApiException("Failed to obtain token");
            var exp = data["obtainKrakenToken"]?["payload"]?["exp"]?.GetValue<long>();
            _tokenExpiry = exp is null ? DateTimeOffset.UtcNow.AddMinutes(50) : DateTimeOffset.FromUnixTimeSeconds(exp.Value);
            _token = token;
            return token;
        }
        finally
        {
            TokenLock.Release();
        }
    }

    private async Task<JsonNode> SendAsync(string query, CancellationToken ct)
    {
        var token = await EnsureTokenAsync(ct);
        return await PostAsync(options.BackendUrl, query, token, ct);
    }

    private async Task<JsonNode> PostAsync(Uri url, string query, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(new { query }) };
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", token);

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        JsonNode? json = null;
        try { json = JsonNode.Parse(body); } catch (JsonException) { }

        if (json?["errors"] is JsonArray { Count: > 0 } errors)
            throw new OctopusApiException(string.Join("; ", errors.Select(e => e?["message"]?.GetValue<string>())));
        if (!response.IsSuccessStatusCode || json?["data"] is not { } data)
            throw new OctopusApiException($"HTTP {(int)response.StatusCode}: {body}");
        return data;
    }
}

public sealed class OctopusApiException(string message) : Exception(message);

public sealed record OctopusOptions(string ApiKey, string AccountNumber, Uri TokenUrl, Uri BackendUrl)
{
    public static readonly Uri DefaultTokenUrl = new("https://api.oegb-kraken.energy/v1/graphql/");
    public static readonly Uri DefaultBackendUrl = new("https://api.backend.octopus.energy/v1/graphql/");
}
