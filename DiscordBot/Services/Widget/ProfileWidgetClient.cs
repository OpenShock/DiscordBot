using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace OpenShock.DiscordBot.Services.Widget;

public enum ProfileWidgetResult
{
    Success,

    /// <summary>
    /// Discord answered 403. Either the user no longer grants <c>application_identities.write</c>, or the whole
    /// application isn't allowed to write game stats (e.g. the game isn't claimed); the response doesn't tell which.
    /// </summary>
    Forbidden,

    /// <summary>Anything else (rate limits, outages), worth retrying later.</summary>
    Failed
}

/// <summary>
/// Writes Game Stats Widget data through Discord's Application Identity Profile API, authorized with the bot token.
/// </summary>
public sealed class ProfileWidgetClient
{
    private readonly HttpClient _http;
    private readonly DiscordBotConfig _config;
    private readonly ILogger<ProfileWidgetClient> _logger;

    public ProfileWidgetClient(HttpClient http, DiscordBotConfig config, ILogger<ProfileWidgetClient> logger)
    {
        _http = http;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Replaces the user's widget data for the given OpenShock identity. Discord replaces the whole data object on
    /// every PATCH, so <paramref name="data"/> must always be complete; an empty object clears it.
    /// </summary>
    public async Task<ProfileWidgetResult> UpdateAsync(ulong applicationId, ulong discordId, Guid openShockId,
        JsonObject data, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch,
            $"https://discord.com/api/v10/applications/{applicationId}/users/{discordId}/identities/{openShockId}/profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", _config.Token);
        request.Content = JsonContent.Create(new JsonObject { ["data"] = data });

        using var response = await _http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return ProfileWidgetResult.Success;

        _logger.LogWarning("Profile widget update for {DiscordId} failed with {Status}: {Error}",
            discordId, response.StatusCode, await response.Content.ReadAsStringAsync(ct));

        return response.StatusCode == HttpStatusCode.Forbidden
            ? ProfileWidgetResult.Forbidden
            : ProfileWidgetResult.Failed;
    }

    /// <summary>
    /// Deletes the profile-only identity (provider type <c>NONE</c>) the first <see cref="UpdateAsync"/> created,
    /// widget data included. Discord only accepts writes for the provider issued user id of an existing identity,
    /// so the old one has to go before writing for another OpenShock account. An identity that's already gone
    /// counts as deleted.
    /// </summary>
    public async Task<ProfileWidgetResult> DeleteAsync(ulong applicationId, ulong discordId, Guid openShockId,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://discord.com/api/v10/users/{discordId}/application-identities/{applicationId}/NONE/{openShockId}/delete");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", _config.Token);

        using var response = await _http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            return ProfileWidgetResult.Success;

        _logger.LogWarning("Profile widget identity delete for {DiscordId} failed with {Status}: {Error}",
            discordId, response.StatusCode, await response.Content.ReadAsStringAsync(ct));

        return response.StatusCode == HttpStatusCode.Forbidden
            ? ProfileWidgetResult.Forbidden
            : ProfileWidgetResult.Failed;
    }
}
