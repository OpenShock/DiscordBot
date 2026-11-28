namespace OpenShock.DiscordBot.OpenShockDiscordDb;

/// <summary>
/// A Discord Application Identity the bot created by writing a user's profile widget. Deliberately not tied to
/// <see cref="User"/>: it has to outlive the user unlinking, so the bot can still delete the identity afterwards.
/// </summary>
public class WidgetIdentity
{
    public ulong DiscordId { get; set; }

    /// <summary>The provider issued user id the identity was created with.</summary>
    public Guid OpenShockId { get; set; }

    /// <summary>The widget data last written, null when unknown and the next sync has to write it in full.</summary>
    public string? Data { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
