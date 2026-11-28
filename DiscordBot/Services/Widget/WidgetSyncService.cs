using System.Text.Json.Nodes;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenShock.DiscordBot.OpenShockDiscordDb;

namespace OpenShock.DiscordBot.Services.Widget;

/// <summary>
/// Periodically pushes the OpenShock control stats of users who granted <c>application_identities.write</c> to
/// their Discord profile widget. Each tick costs one stats request: the API only reports users whose stats changed
/// since the previous cursor, and users seen for the first time get one full sync. A widget is only written when
/// its data actually differs from what was last written. Every identity written is recorded in
/// <see cref="OpenShockDiscordContext.WidgetIdentities"/> and deleted at Discord once the user unlinks, revokes or
/// re-links another account, across restarts too.
/// </summary>
public sealed class WidgetSyncService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly DiscordSocketClient _client;
    private readonly WidgetSyncConfig _config;
    private readonly ILogger<WidgetSyncService> _logger;

    private DateTime? _cursor;

    /// <summary>Set when Discord refused every write, see <see cref="WidgetSyncConfig.ForbiddenPause"/>.</summary>
    private DateTime _pausedUntil;

    public WidgetSyncService(IServiceProvider services, DiscordSocketClient client, DiscordBotConfig config,
        ILogger<WidgetSyncService> logger)
    {
        _services = services;
        _client = client;
        _config = config.Widget;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_config.AutomationToken))
        {
            _logger.LogInformation("No widget automation token configured, profile widget sync is disabled");
            return;
        }

        using var timer = new PeriodicTimer(_config.Interval);
        do
        {
            try
            {
                await SyncAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(e, "Profile widget sync failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow < _pausedUntil) return;

        // The bot user's id is the application id, unknown until the gateway logged in
        if (_client.CurrentUser is not { } bot) return;
        var applicationId = bot.Id;

        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockDiscordContext>();
        var stats = scope.ServiceProvider.GetRequiredService<ControlStatsClient>();
        var widgets = scope.ServiceProvider.GetRequiredService<ProfileWidgetClient>();

        var authorized = (await db.Users.Where(x => x.WidgetAuthorized)
                .Select(x => new { x.DiscordId, x.OpenshockId, x.ApiServer })
                .ToArrayAsync(ct))
            .Where(x => IsSyncedServer(x.ApiServer))
            .ToDictionary(x => x.DiscordId, x => x.OpenshockId);

        // Persisted, so identities of users who unlinked while the bot was down are still cleaned up
        var identities = await db.WidgetIdentities.ToDictionaryAsync(x => x.DiscordId, ct);

        // Unlinked, revoked or re-linked to another OpenShock account: delete the identity we created for the old
        // account. Its row stays until Discord confirmed, so a failed delete is retried next tick.
        foreach (var identity in identities.Values.ToArray())
        {
            if (authorized.TryGetValue(identity.DiscordId, out var openShockId) && openShockId == identity.OpenShockId)
                continue;

            var result = await widgets.DeleteAsync(applicationId, identity.DiscordId, identity.OpenShockId, ct);
            // Forbidden: without the scope there is nothing left we're allowed to clean up
            if (result == ProfileWidgetResult.Failed) continue;

            db.WidgetIdentities.Remove(identity);
            identities.Remove(identity.DiscordId);
        }

        await db.SaveChangesAsync(ct);

        // A re-linked user whose old identity couldn't be deleted yet would only get a 400, wait for the delete
        var syncable = authorized
            .Where(x => !identities.TryGetValue(x.Key, out var identity) || identity.OpenShockId == x.Value)
            .ToArray();

        // Users whose last written data is known only need their changes. Everyone else, and everyone after a
        // restart (no cursor yet), gets a full sync.
        var known = _cursor is null
            ? []
            : syncable.Where(x => identities.TryGetValue(x.Key, out var identity) && identity.Data is not null)
                .Select(x => x.Value)
                .ToArray();
        var fresh = syncable.Select(x => x.Value).Except(known).ToArray();

        var updates = new List<UserControlStatTotals>();
        DateTime? cursor = null;

        if (known.Length > 0)
        {
            var changes = await stats.GetChangesAsync(_cursor, known, ct);
            updates.AddRange(changes.Users);
            cursor = changes.Cursor;
        }

        if (fresh.Length > 0)
        {
            var initial = await stats.GetChangesAsync(null, fresh, ct);
            updates.AddRange(initial.Users);
            if (cursor is null || initial.Cursor < cursor) cursor = initial.Cursor;
        }

        var discordIds = syncable.ToDictionary(x => x.Value, x => x.Key);
        var anySucceeded = false;
        var forbidden = new List<ulong>();

        foreach (var totals in updates)
        {
            if (!discordIds.TryGetValue(totals.UserId, out var discordId)) continue;

            var data = BuildWidgetData(totals);
            var serialized = data.ToJsonString();
            identities.TryGetValue(discordId, out var identity);
            if (identity?.Data == serialized) continue;

            var result = await widgets.UpdateAsync(applicationId, discordId, totals.UserId, data, ct);
            if (result == ProfileWidgetResult.Success)
            {
                anySucceeded = true;
                if (identity is null)
                {
                    identity = new WidgetIdentity { DiscordId = discordId, OpenShockId = totals.UserId };
                    db.WidgetIdentities.Add(identity);
                    identities[discordId] = identity;
                }

                identity.Data = serialized;
                identity.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                if (result == ProfileWidgetResult.Forbidden) forbidden.Add(discordId);

                // Unknown data means a full sync next tick, which retries the write. The row itself stays: the
                // identity may exist and has to be deleted on unlink.
                if (identity is not null) identity.Data = null;
            }
        }

        await db.SaveChangesAsync(ct);
        if (cursor is not null) _cursor = cursor;

        if (forbidden.Count == 0) return;

        // A 403 doesn't say whether the user revoked the scope or the application may not write game stats at all
        // (e.g. its game isn't claimed). Only when other writes went through is it about these users; otherwise
        // keep every grant and back off, the users get a full sync once the pause is over.
        if (anySucceeded)
        {
            _logger.LogInformation("Dropping the profile widget grant of {Count} user(s) Discord refused", forbidden.Count);
            await db.Users.Where(x => forbidden.Contains(x.DiscordId))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.WidgetAuthorized, false), ct);
        }
        else
        {
            _pausedUntil = DateTime.UtcNow + _config.ForbiddenPause;
            _logger.LogError(
                "Discord refused all {Count} profile widget write(s) with 403, the application is likely not allowed to write game stats (is the game claimed?). Pausing widget sync until {PausedUntil:u}, user grants are kept",
                forbidden.Count, _pausedUntil);
        }
    }

    private bool IsSyncedServer(string apiServer) =>
        Uri.TryCreate(apiServer, UriKind.Absolute, out var uri) &&
        Uri.Compare(uri, _config.ApiServer, UriComponents.SchemeAndServer, UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>
    /// The widget's dynamic fields. Their names are the "User Data" keys the widget layout maps in the Developer
    /// Portal, so renaming one needs the layout updated too.
    /// </summary>
    private static JsonObject BuildWidgetData(UserControlStatTotals totals)
    {
        var fields = new JsonArray();

        foreach (var (direction, rows) in new[] { ("received", totals.Received), ("given", totals.Given) })
        {
            var shocks = rows.Where(x => x.Type == "Shock").ToArray();

            AddNumber(fields, $"shocks_{direction}", shocks.Sum(x => x.Count));
            AddNumber(fields, $"vibrations_{direction}", rows.Where(x => x.Type == "Vibrate").Sum(x => x.Count));
            AddNumber(fields, $"sounds_{direction}", rows.Where(x => x.Type == "Sound").Sum(x => x.Count));
            AddNumber(fields, $"shock_seconds_{direction}", Math.Round(shocks.Sum(x => x.DurationMs) / 1000.0, 1));
            AddNumber(fields, $"max_shock_intensity_{direction}", shocks.Select(x => (int)x.MaxIntensity).DefaultIfEmpty().Max());
        }

        return new JsonObject { ["dynamic"] = fields };
    }

    private static void AddNumber(JsonArray fields, string name, JsonNode value) =>
        fields.Add(new JsonObject { ["type"] = 2, ["name"] = name, ["value"] = value });
}
