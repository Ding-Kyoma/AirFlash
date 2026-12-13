namespace AirFlash.Core;

/// <summary>Resolves a selected receiver to its native stereo group when discovery confirms ownership.</summary>
public static class ReceiverSelection
{
    // Playback retains its transport across discovery changes. A new attempt needs
    // a current catalog row, even when the previous session still has an address.
    public static Receiver? ResolveReconnect(Receiver previous, IReadOnlyList<Receiver> catalog,
        IReadOnlyDictionary<string, string> migrations, AppSettings settings)
    {
        var selected = ResolvePlayback(previous, catalog);
        if (selected is null) return null;
        var id = selected.IsManual || selected.IsGroup ? selected.Id
            : ReceiverIdentity.Resolve(migrations.GetValueOrDefault(selected.Id, selected.Id), settings.ReceiverAliases);
        var current = catalog.FirstOrDefault(r => r.Id == id);
        if (current is not { Online: true, Complete: true } || settings.ReadOptions(id).Hidden
            || current.IsManual != selected.IsManual || current.IsGroup != selected.IsGroup
            || current.IsSoftwareGroup != selected.IsSoftwareGroup) return null;
        if (selected.IsManual && (selected.Port != current.Port
            || !StringComparer.OrdinalIgnoreCase.Equals(selected.Address, current.Address))) return null;
        return current;
    }

    /// <summary>Returns the confirmed owner, the unchanged selection when no owner is known, or null for ambiguous ownership.</summary>
    public static Receiver? ResolvePlayback(Receiver selected, IEnumerable<Receiver> catalog)
    {
        if (selected.IsManual || selected.IsGroup) return selected;
        var id = ReceiverIdentity.Normalize(selected.Id);
        if (id.Length == 0) return selected;
        var broadcast = ReceiverIdentity.IsBroadcast(id);
        var owners = catalog.Where(root => root.Online && !root.IsManual && !root.IsSoftwareGroup)
            .SelectMany(root => root.Peers.Where(member => member.Online && !member.IsManual).Select(member => (Root: root, Member: member)))
            .Where(owner => ReceiverIdentity.Normalize(owner.Member.Id) == id
                || broadcast && owner.Member.Aliases.Any(alias => ReceiverIdentity.IsBroadcast(alias) && ReceiverIdentity.Normalize(alias) == id))
            .ToArray();
        if (owners.Length == 0) return selected;
        // An alias shared by distinct physical receivers is not proof of group ownership.
        if (owners.Select(owner => ReceiverIdentity.Normalize(owner.Member.Id)).Distinct(StringComparer.Ordinal).Take(2).Count() > 1) return null;
        var groups = owners.Where(owner => owner.Root.IsGroup).Select(owner => owner.Root).DistinctBy(group => group.Id, StringComparer.Ordinal).Take(2).ToArray();
        return groups.Length switch { 0 => selected, 1 => groups[0], _ => null };
    }
}
