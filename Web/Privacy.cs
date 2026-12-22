using LoggingWayMaster.Data;

namespace LoggingWayMaster.Web;

// What other people get to see of a user, following their UserSettings. The user always sees all of their own data.
// Characters nobody owns (unlinked) and encounters of deleted users have no settings and stay public
public static class Privacy
{
    public static readonly CharacterRef Anonymous = new(null, "Anonymous", "", "", null, null);

    // Pages: a private one opens for its owner, and for admins who may have to moderate it
    public static bool CanSee(Visibility visibility, Guid? ownerId, WebUser? viewer) =>
        visibility == Visibility.Public || (ownerId is not null && ownerId == viewer?.Id) || viewer?.IsAdmin == true;

    // On leaderboards, where admins get no special treatment. character.User must be loaded
    public static bool IsAnonymous(Character character, Guid? viewerId) =>
        character.User is { } owner && owner.Id != viewerId && owner.Settings.RankingsVisibility == Visibility.Private;

    // A ranked parse as leaderboards and the home page list it: an anonymous one links nowhere, since its report and
    // profile would give the name away. EncounterId is null when the report is not to be linked. character.User must be loaded
    public static (CharacterRef Character, long? EncounterId) Listed(Character character, long encounterId, Guid uploadedBy, Visibility parses, Guid? viewerId)
    {
        var ownReport = uploadedBy == viewerId;
        if (IsAnonymous(character, viewerId))
            return (Anonymous, ownReport ? encounterId : null);

        var shown = CharacterRef.From(character);
        if (character.User is { } owner && owner.Id != viewerId && owner.Settings.ProfileVisibility == Visibility.Private)
            shown = shown with { Id = null };
        return (shown, parses == Visibility.Public || ownReport ? encounterId : null);
    }
}
