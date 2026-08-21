using System.IO;
using System.Reflection;
using System.Text.Json;

namespace BossMod;

// serialization for pushing a single encounter-specific config node over the multibox transport,
// so every client resolves a fight with the same assignments. The envelope carries the node's
// type name explicitly, since a config node doesn't serialize its own identity.
// Only nodes inside the "Encounter-specific settings" tree are eligible: a message naming any
// other node is dropped, so a garbled or hostile payload can't rewrite an alt's window layout,
// AI settings or hotkeys.
public static class EncounterConfigSync
{
    // depth limit guards against a ConfigDisplay.Parent cycle introduced by a future module
    private const int MaxParentDepth = 16;

    public static string Serialize(ConfigNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = Serialization.WriteJson(stream, indented: false))
        {
            writer.WriteStartObject();
            writer.WriteString("type", node.GetType().FullName);
            writer.WritePropertyName("payload");
            node.Serialize(writer, Serialization.BuildSerializationOptions());
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // applies the synced node into the local config root and fires its Modified event, which
    // persists it through the normal config save path; returns the applied node type, or null if
    // the message named an unknown, non-encounter or locally-absent node
    public static Type? Apply(ConfigRoot root, string json)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(json);
            if (!jdoc.RootElement.TryGetProperty("type", out var jtype) || jtype.GetString() is not { Length: > 0 } typeName)
                return null;
            if (!jdoc.RootElement.TryGetProperty("payload", out var jpayload) || jpayload.ValueKind != JsonValueKind.Object)
                return null;

            var node = FindEncounterNode(root, typeName);
            if (node == null)
            {
                Service.Log($"[EncounterConfig] Ignoring synced config for '{typeName}': not an encounter-specific config node on this client");
                return null;
            }

            var type = node.GetType();
            try
            {
                node.Deserialize(jpayload, Serialization.BuildSerializationOptions());
            }
            catch (AggregateException ex)
            {
                // same policy as loading the config file: keep whatever fields did parse rather
                // than dropping the whole push, and say which node was partial
                Service.Log($"[EncounterConfig] Synced config for {type.Name} applied with {ex.InnerExceptions.Count} unreadable field(s)");
            }
            node.Modified.Fire();
            return type;
        }
        catch (Exception ex)
        {
            Service.Log($"[EncounterConfig] Failed to apply synced config: {ex}");
            return null;
        }
    }

    // the local node holding a boss module's settings, or null when the module declares no config
    // (most don't), its config sits outside the encounter tree, or it isn't registered locally
    public static ConfigNode? NodeFor(ConfigRoot root, Type? configType)
        => configType != null && IsEncounterConfig(configType) ? root._nodes.GetValueOrDefault(configType) : null;

    // a node belongs to the encounter tree when its ConfigDisplay.Parent chain reaches ModuleConfig;
    // ModuleConfig itself is only the tree root and carries no settings of its own
    public static bool IsEncounterConfig(Type type)
    {
        var parent = type.GetCustomAttribute<ConfigDisplayAttribute>()?.Parent;
        for (var depth = 0; parent != null && depth < MaxParentDepth; ++depth)
        {
            if (parent == typeof(ModuleConfig))
                return true;
            parent = parent.GetCustomAttribute<ConfigDisplayAttribute>()?.Parent;
        }
        return false;
    }

    // matches by name against the local node table rather than resolving the type from the
    // message, so a message can never make this client load a type it doesn't already own
    private static ConfigNode? FindEncounterNode(ConfigRoot root, string typeName)
    {
        foreach (var (t, node) in root._nodes)
            if (t.FullName == typeName && IsEncounterConfig(t))
                return node;
        return null;
    }
}
