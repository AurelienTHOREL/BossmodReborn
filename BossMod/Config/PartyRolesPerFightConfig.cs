namespace BossMod;

[ConfigDisplay(Name = "Party roles per fight", Order = 3, Parent = typeof(PartyRolesConfig))]
public sealed class PartyRolesPerFightConfig : ConfigNode
{
    // module full type name -> (contentId -> role); players absent from an override inherit
    // their global PartyRolesConfig role. Only deviations are stored.
    public Dictionary<string, Dictionary<ulong, PartyRolesConfig.Assignment>> Overrides = [];

    public Dictionary<ulong, PartyRolesConfig.Assignment>? For(Type? moduleType)
        => moduleType?.FullName is { } key ? Overrides.GetValueOrDefault(key) : null;
}
