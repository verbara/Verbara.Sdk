using System.Text.Json.Nodes;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>A DTO reachable from a provider JSON context.</summary>
internal sealed record ContractTypeRef(string Type, string Context);

/// <summary>A text-frame send site: its repository-relative file and its payload expression, whitespace removed.</summary>
internal sealed record TextSendSite(string File, string Payload);

/// <summary>Everything the scope guard judges, already read: the scans of <c>src/</c> and the files under <c>contracts/</c>.</summary>
/// <param name="ReachableTypes">The closure of the three provider contexts, receive and send.</param>
/// <param name="SendSites">Every text-frame send the scan found.</param>
/// <param name="DispatchValues">Per reply union, every value its provider class compares with the discriminator.</param>
/// <param name="Inventory"><c>contracts/message-inventory.json</c>.</param>
/// <param name="Exclusions"><c>contracts/coverage-exclusions.json</c>.</param>
/// <param name="Manifests">Per contract slug, its <c>scope.json</c>.</param>
/// <param name="Contracts">Per contract slug, its <c>normalized.json</c>.</param>
internal sealed record ProviderContractScopeInputs(
    IReadOnlyList<ContractTypeRef> ReachableTypes,
    IReadOnlyList<TextSendSite> SendSites,
    IReadOnlyDictionary<string, IReadOnlySet<string>> DispatchValues,
    JsonNode Inventory,
    JsonNode Exclusions,
    IReadOnlyDictionary<string, JsonNode> Manifests,
    IReadOnlyDictionary<string, JsonNode> Contracts);

/// <summary>
/// Decides what the provider drift job must watch: every provider DTO, every text frame the SDK sends and every
/// message kind it receives on a contracted surface is mapped to a subtree of a vendored contract's normalized form,
/// or named in <c>contracts/coverage-exclusions.json</c> with a kind and a reason. Never both, never neither.
/// </summary>
/// <remarks>
/// Received kinds come from two independent sources, so completeness never rests on how the SDK happens to dispatch:
/// the message list of the channel or union in the contract, and the values the provider class compares with the
/// discriminator. A kind the SDK neither compares nor reads a field of may be <c>listed</c>: covered by the subtree
/// that holds the message list, so its rename or removal is drift and its body is not. This guard proves the
/// inventories agree; whether a vendor still publishes what is pinned is the drift job's question.
/// </remarks>
internal static class ProviderContractScopeGuard
{
    /// <summary>The four exclusion kinds.</summary>
    public static readonly IReadOnlySet<string> ExclusionKinds =
        new HashSet<string>(["no-contract", "withheld", "sdk-authored", "beyond-contract"], StringComparer.Ordinal);

    /// <summary>The provider JSON contexts the type closure starts from.</summary>
    public static readonly IReadOnlyList<string> Contexts = ["VoiceAiSttJsonContext", "VoiceAiTtsJsonContext", "RealtimeJsonContext"];

    // The normalizer's strip list (scripts/normalize-contract.py STRIP_KEYS and STRIP_PREFIX).
    private static readonly HashSet<string> StrippedKeys =
        new HashSet<string>(["description", "example", "examples", "summary", "title"], StringComparer.Ordinal);

    private const string StrippedPrefix = "x-";

    /// <summary>Every violation of the scope rules, as one line each; empty when the inventories agree.</summary>
    public static IReadOnlyList<string> Evaluate(ProviderContractScopeInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var violations = new List<string>();

        var subtrees = ReadManifests(inputs, violations);
        var exclusions = ReadExclusions(inputs.Exclusions, violations);
        CheckTypes(inputs, subtrees, exclusions, violations);

        var surfaces = ReadSurfaces(inputs, subtrees, violations);
        var messageItems = new HashSet<(string Surface, string Inventory, string Message)>();
        CheckSends(inputs, surfaces, subtrees, exclusions, messageItems, violations);
        CheckReceives(inputs, surfaces, subtrees, exclusions, messageItems, violations);

        foreach (var exclusion in exclusions.Where(item => item.Message is not null))
        {
            if (!messageItems.Contains((exclusion.Surface, exclusion.Inventory!, exclusion.Message!)))
                violations.Add($"exclusion for {exclusion.Inventory} message '{exclusion.Message}' on {exclusion.Surface} is stale: "
                    + "no inventory entry holds that message any more; remove it.");
        }

        return violations;
    }

    /// <summary>
    /// The discriminator values of every message in the list at <paramref name="listPointer"/>: each element is followed
    /// through <c>$ref</c> to a message (and its <c>payload</c>) or a schema, whose <paramref name="discriminator"/>
    /// property gives a <c>const</c> or every value of an <c>enum</c>. A message without one is acceptable only when
    /// its name is in <paramref name="nonText"/> (a binary frame).
    /// </summary>
    public static IReadOnlySet<string> ContractKinds(JsonNode contract, string listPointer, string discriminator,
        IReadOnlySet<string> nonText, string surface, List<string> problems) =>
        ContractKinds(contract, listPointer, discriminator, nonText, surface, problems, new HashSet<string>(StringComparer.Ordinal));

    private static HashSet<string> ContractKinds(JsonNode contract, string listPointer, string discriminator,
        IReadOnlySet<string> nonText, string surface, List<string> problems, HashSet<string> seenNonText)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(nonText);
        ArgumentNullException.ThrowIfNull(problems);

        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var list = Resolve(contract, listPointer);
        IEnumerable<JsonNode?> items = list switch
        {
            JsonArray array => array,
            JsonObject map => map.Select(pair => pair.Value),
            _ => [],
        };
        if (list is not (JsonArray or JsonObject))
        {
            problems.Add($"{surface}: message list '{listPointer}' does not resolve to a list in the normalized contract.");
            return kinds;
        }

        foreach (var item in items)
        {
            var reference = (item as JsonObject)?["$ref"]?.GetValue<string>();
            var message = Dereference(contract, item);
            var name = (message?["name"] as JsonValue)?.GetValue<string>()
                ?? reference?.Split('/')[^1] ?? "(unnamed)";
            var payload = message?["payload"] is { } inner ? Dereference(contract, inner) : message;
            var property = Dereference(contract, payload?["properties"]?[discriminator]);
            var values = Values(property);
            if (values.Count == 0)
            {
                if (nonText.Contains(name)) seenNonText.Add(name);
                else problems.Add($"{surface}: contract message '{name}' has no `{discriminator}` const or enum; "
                    + "if it is a binary frame, acknowledge it in the surface's non_text list.");
                continue;
            }

            kinds.UnionWith(values);
        }

        return kinds;
    }

    /// <summary>
    /// The node at a JSON Pointer (<c>/a/b~1c</c>) or a local reference (<c>#/a/b</c>), or null. A vendor reference whose
    /// key holds an unescaped <c>/</c> is followed by joining segments until a key matches.
    /// </summary>
    public static JsonNode? Resolve(JsonNode root, string pointer)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(pointer);
        var path = pointer.StartsWith('#') ? pointer[1..] : pointer;
        if (path.Length == 0) return root;
        if (!path.StartsWith('/')) return null;
        var segments = path[1..].Split('/').Select(Unescape).ToArray();
        return Walk(root, segments, 0);
    }

    /// <summary>The inputs read from this repository: the scans of <c>src/</c> and the files under <c>contracts/</c>.</summary>
    public static ProviderContractScopeInputs ReadTree()
    {
        var srcRoot = SrcTreeSource.SrcRoot();
        var repoRoot = Directory.GetParent(srcRoot)!.FullName;
        var sources = SrcTreeSource.EnumerateSrcSources()
            .Select(file => (Path: Path.GetRelativePath(repoRoot, file).Replace(Path.DirectorySeparatorChar, '/'), File: file))
            .Where(file => ProviderDtoCoverageScanner.IsInScope(file.Path))
            .ToDictionary(file => file.Path, file => File.ReadAllText(file.File), StringComparer.Ordinal);

        var contractsRoot = Path.Join(repoRoot, "contracts");
        var inventory = ReadJson(Path.Join(contractsRoot, "message-inventory.json"));
        var exclusions = ReadJson(Path.Join(contractsRoot, "coverage-exclusions.json"));
        var manifests = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var contracts = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var directory in Directory.GetDirectories(contractsRoot).Order(StringComparer.Ordinal))
        {
            var scope = Path.Join(directory, "scope.json");
            if (!File.Exists(scope)) continue;
            var slug = Path.GetFileName(directory);
            manifests[slug] = ReadJson(scope);
            contracts[slug] = ReadJson(Path.Join(directory, "normalized.json"));
        }

        var dispatch = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var entry in inventory["receive"]?.AsArray() ?? [])
        {
            var union = (string)entry!["union"]!;
            var files = entry["dispatch"]!.AsArray().Select(file => (string)file!).ToArray();
            dispatch[union] = ProviderContractScopeScanner.DispatchValues(sources, files, (string)entry["member"]!);
        }

        return new ProviderContractScopeInputs(
            ProviderDtoCoverageScanner.ContextClosure(sources, [.. Contexts]),
            ProviderContractScopeScanner.TextSendSites(sources),
            dispatch, inventory, exclusions, manifests, contracts);
    }

    // ---------------------------------------------------------------- manifests and exclusions

    private sealed record SubtreeEntry(string Slug, string Id, string Pointer, IReadOnlyList<string> Types);

    private sealed record ExclusionEntry(string? Type, string? Context, string? Message, string? Inventory, string Surface, string Label);

    private sealed record SurfaceEntry(string Name, string? Contract, IReadOnlySet<string> ServerKinds, IReadOnlySet<string> ClientKinds);

    private static Dictionary<(string Slug, string Id), SubtreeEntry> ReadManifests(ProviderContractScopeInputs inputs, List<string> violations)
    {
        var subtrees = new Dictionary<(string Slug, string Id), SubtreeEntry>();
        foreach (var (slug, manifest) in inputs.Manifests.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!inputs.Contracts.TryGetValue(slug, out var contract))
            {
                violations.Add($"{slug}/scope.json has no normalized.json beside it.");
                continue;
            }

            foreach (var node in manifest["subtrees"]?.AsArray() ?? [])
            {
                var id = Text(node?["id"]);
                var pointer = Text(node?["pointer"]);
                if (id is null || pointer is null)
                {
                    violations.Add($"{slug}/scope.json: a subtree needs a non-empty `id` and `pointer`.");
                    continue;
                }

                var types = node!["types"]?.AsArray().Select(type => (string)type!).ToArray() ?? [];
                if (!subtrees.TryAdd((slug, id), new SubtreeEntry(slug, id, pointer, types)))
                {
                    violations.Add($"{slug}/scope.json: subtree id '{id}' is declared twice.");
                    continue;
                }

                if (Resolve(contract, pointer) is not null) continue;
                var stripped = StrippedSegment(contract, pointer);
                violations.Add(stripped is null
                    ? $"{slug}/scope.json: subtree '{id}' pointer '{pointer}' does not resolve in normalized.json."
                    : $"{slug}/scope.json: subtree '{id}' pointer '{pointer}' points into documentation the normalized form strips "
                        + $"(`{stripped}`); a drift diff there would always be empty.");
            }
        }

        return subtrees;
    }

    private static List<ExclusionEntry> ReadExclusions(JsonNode exclusions, List<string> violations)
    {
        var entries = new List<ExclusionEntry>();
        foreach (var node in exclusions["exclusions"]?.AsArray() ?? [])
        {
            var type = Text(node?["type"]);
            var message = Text(node?["message"]);
            var surface = Text(node?["surface"]) ?? "";
            var label = type is not null ? $"type {type}" : $"message '{message}' on {surface}";
            if ((type is null) == (message is null))
            {
                violations.Add($"exclusion {label}: name exactly one of `type` or `message`.");
                continue;
            }

            var kind = Text(node!["kind"]);
            if (kind is null || !ExclusionKinds.Contains(kind))
                violations.Add($"exclusion {label}: `kind` '{kind}' is not one of {string.Join(", ", ExclusionKinds.Order(StringComparer.Ordinal))}.");
            if (Text(node["reason"]) is null)
                violations.Add($"exclusion {label}: `reason` is empty; say why it is not watched.");
            if (surface.Length == 0)
                violations.Add($"exclusion {label}: `surface` is empty.");

            var inventory = Text(node["inventory"]);
            if (message is not null && inventory is not ("send" or "receive"))
                violations.Add($"exclusion {label}: `inventory` must be \"send\" or \"receive\".");
            var context = Text(node["context"]);
            if (type is not null && context is null)
                violations.Add($"exclusion {label}: `context` is empty.");

            entries.Add(new ExclusionEntry(type, context, message, inventory, surface, kind ?? ""));
        }

        return entries;
    }

    private static void CheckTypes(ProviderContractScopeInputs inputs, Dictionary<(string Slug, string Id), SubtreeEntry> subtrees,
        List<ExclusionEntry> exclusions, List<string> violations)
    {
        var mapped = subtrees.Values.SelectMany(subtree => subtree.Types.Select(type => (Type: type, Subtree: subtree)))
            .ToLookup(item => item.Type, item => item.Subtree, StringComparer.Ordinal);
        var excluded = exclusions.Where(item => item.Type is not null).ToLookup(item => item.Type!, StringComparer.Ordinal);
        var reachable = inputs.ReachableTypes.ToLookup(item => item.Type, StringComparer.Ordinal);

        foreach (var type in inputs.ReachableTypes.OrderBy(item => item.Context, StringComparer.Ordinal).ThenBy(item => item.Type, StringComparer.Ordinal))
        {
            var isMapped = mapped.Contains(type.Type);
            var exclusion = excluded[type.Type].FirstOrDefault();
            if (!isMapped && exclusion is null)
                violations.Add($"type {type.Type} ({type.Context}) is reachable but has neither a manifest subtree naming it nor an exclusion.");
            else if (isMapped && exclusion is not null)
                violations.Add($"type {type.Type} ({type.Context}) is both mapped ({string.Join(", ", mapped[type.Type].Select(s => s.Slug + "#" + s.Id))}) "
                    + "and excluded; keep one.");
            else if (exclusion is not null && exclusion.Context != type.Context)
                violations.Add($"exclusion for type {type.Type} names context {exclusion.Context}, but the type is reached from {type.Context}.");
        }

        foreach (var exclusion in exclusions.Where(item => item.Type is not null && !reachable.Contains(item.Type!)))
            violations.Add($"exclusion for type {exclusion.Type} is stale: no provider context reaches that type any more; remove it.");
        foreach (var group in mapped.Where(group => !reachable.Contains(group.Key)))
            violations.Add($"manifest subtree {string.Join(", ", group.Select(s => s.Slug + "#" + s.Id))} names type {group.Key}, "
                + "which no provider context reaches; remove it.");
    }

    // ---------------------------------------------------------------- messages

    private static Dictionary<string, SurfaceEntry> ReadSurfaces(ProviderContractScopeInputs inputs,
        Dictionary<(string Slug, string Id), SubtreeEntry> subtrees, List<string> violations)
    {
        var surfaces = new Dictionary<string, SurfaceEntry>(StringComparer.Ordinal);
        foreach (var (name, node) in inputs.Inventory["surfaces"]?.AsObject() ?? [])
        {
            var contractSlug = Text(node?["contract"]);
            if (contractSlug is null)
            {
                surfaces[name] = new SurfaceEntry(name, null, new HashSet<string>(), new HashSet<string>());
                continue;
            }

            if (!inputs.Contracts.TryGetValue(contractSlug, out var contract))
            {
                violations.Add($"surface {name} names contract '{contractSlug}', which has no scope.json and normalized.json.");
                surfaces[name] = new SurfaceEntry(name, null, new HashSet<string>(), new HashSet<string>());
                continue;
            }

            var discriminator = Text(node!["discriminator"]) ?? "type";
            var nonText = node["non_text"]?.AsArray().Select(item => (string)item!).ToHashSet(StringComparer.Ordinal)
                ?? new HashSet<string>(StringComparer.Ordinal);
            var seenNonText = new HashSet<string>(StringComparer.Ordinal);
            var server = KindsOf("server_messages");
            var client = KindsOf("client_messages");
            foreach (var stale in nonText.Except(seenNonText).Order(StringComparer.Ordinal))
                violations.Add($"{name}: non_text names '{stale}', which is not a contract message without a discriminator.");
            surfaces[name] = new SurfaceEntry(name, contractSlug, server, client);

            IReadOnlySet<string> KindsOf(string key)
            {
                var id = Text(node[key]);
                if (id is null)
                {
                    violations.Add($"{name}: `{key}` is empty.");
                    return new HashSet<string>();
                }

                if (!subtrees.TryGetValue((contractSlug, id), out var subtree))
                {
                    violations.Add($"{name}: `{key}` names subtree '{id}', which {contractSlug}/scope.json does not declare.");
                    return new HashSet<string>();
                }

                return ContractKinds(contract, subtree.Pointer, discriminator, nonText, name, violations, seenNonText);
            }
        }

        return surfaces;
    }

    private static void CheckSends(ProviderContractScopeInputs inputs, Dictionary<string, SurfaceEntry> surfaces,
        Dictionary<(string Slug, string Id), SubtreeEntry> subtrees, List<ExclusionEntry> exclusions,
        HashSet<(string Surface, string Inventory, string Message)> items, List<string> violations)
    {
        var found = inputs.SendSites.GroupBy(site => site).ToDictionary(group => group.Key, group => group.Count());
        var listed = new Dictionary<TextSendSite, int>();
        foreach (var node in inputs.Inventory["send"]?.AsArray() ?? [])
        {
            var site = new TextSendSite(Text(node?["file"]) ?? "", Text(node?["payload"]) ?? "");
            listed[site] = listed.GetValueOrDefault(site) + 1;
            var surfaceName = Text(node!["surface"]) ?? "";
            if (!surfaces.TryGetValue(surfaceName, out var surface))
            {
                violations.Add($"send site {site.File} ({site.Payload}) names surface '{surfaceName}', which the inventory does not declare.");
                continue;
            }

            var messages = node["messages"]?.AsArray() ?? [];
            if (messages.Count == 0)
                violations.Add($"send site {site.File} ({site.Payload}) names no message.");
            foreach (var message in messages)
            {
                var name = Text(message?["name"]) ?? "";
                items.Add((surface.Name, "send", name));
                var mapping = Mapping(message!);
                var exclusion = Excluded(exclusions, surface.Name, "send", name);
                if (message!["listed"] is not null)
                    violations.Add($"send message '{name}' on {surface.Name} is marked listed; a message the SDK writes must be mapped to its own subtree.");
                CheckMapping(surface, mapping, subtrees, $"send message '{name}' on {surface.Name}", violations);
                if (mapping.Length == 0 && exclusion is null)
                    violations.Add($"send message '{name}' on {surface.Name} ({site.File}, {site.Payload}) is neither mapped nor excluded.");
                else if (mapping.Length > 0 && exclusion is not null)
                    violations.Add($"send message '{name}' on {surface.Name} is both mapped and excluded; keep one.");
                else if (mapping.Length > 0 && surface.Contract is not null && !surface.ClientKinds.Contains(name))
                    violations.Add($"send message '{name}' on {surface.Name} is mapped, but the contract does not list it among the client messages.");
                if (exclusion?.Label == "beyond-contract" && surface.ClientKinds.Contains(name))
                    violations.Add($"send message '{name}' on {surface.Name} is excluded as beyond-contract, but the contract lists it; map it.");
            }
        }

        foreach (var (site, count) in found.OrderBy(pair => pair.Key.File, StringComparer.Ordinal))
        {
            for (var missing = count - listed.GetValueOrDefault(site); missing > 0; missing--)
                violations.Add($"text-frame send site {site.File} ({site.Payload}) was found by the scan but has no inventory entry.");
        }

        foreach (var (site, count) in listed.OrderBy(pair => pair.Key.File, StringComparer.Ordinal))
        {
            for (var extra = count - found.GetValueOrDefault(site); extra > 0; extra--)
                violations.Add($"inventory entry for send site {site.File} ({site.Payload}) is stale: the send site no longer exists.");
        }
    }

    private static void CheckReceives(ProviderContractScopeInputs inputs, Dictionary<string, SurfaceEntry> surfaces,
        Dictionary<(string Slug, string Id), SubtreeEntry> subtrees, List<ExclusionEntry> exclusions,
        HashSet<(string Surface, string Inventory, string Message)> items, List<string> violations)
    {
        var reachable = inputs.ReachableTypes.Select(type => type.Type).ToHashSet(StringComparer.Ordinal);
        foreach (var node in inputs.Inventory["receive"]?.AsArray() ?? [])
        {
            var union = Text(node?["union"]) ?? "";
            var surfaceName = Text(node!["surface"]) ?? "";
            if (!surfaces.TryGetValue(surfaceName, out var surface) || surface.Contract is null)
            {
                violations.Add($"receive union {union} names surface '{surfaceName}', which has no contract in the inventory.");
                continue;
            }

            if (!reachable.Contains(union))
                violations.Add($"receive union {union} is not a type any provider context reaches.");

            var compared = inputs.DispatchValues.TryGetValue(union, out var values) ? values : new HashSet<string>();
            var required = new HashSet<string>(surface.ServerKinds, StringComparer.Ordinal);
            required.UnionWith(compared);

            var kinds = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            foreach (var kind in node["kinds"]?.AsArray() ?? [])
            {
                var name = Text(kind?["name"]) ?? "";
                if (!kinds.TryAdd(name, kind!))
                    violations.Add($"receive union {union} lists kind '{name}' twice.");
            }

            foreach (var name in required.Order(StringComparer.Ordinal).Where(name => !kinds.ContainsKey(name)))
            {
                var source = surface.ServerKinds.Contains(name) ? "the contract lists it" : "the dispatch compares it";
                violations.Add($"receive union {union} on {surface.Name}: kind '{name}' has no inventory entry ({source}).");
            }

            foreach (var (name, kind) in kinds)
            {
                if (!required.Contains(name))
                {
                    violations.Add($"receive union {union} on {surface.Name}: kind '{name}' is stale: neither the contract lists it nor the dispatch compares it.");
                    continue;
                }

                items.Add((surface.Name, "receive", name));
                var mapping = Mapping(kind);
                var isListed = kind["listed"]?.GetValue<bool>() == true;
                var exclusion = Excluded(exclusions, surface.Name, "receive", name);
                CheckMapping(surface, mapping, subtrees, $"receive kind '{name}' of {union}", violations);
                var ways = (mapping.Length > 0 ? 1 : 0) + (isListed ? 1 : 0) + (exclusion is not null ? 1 : 0);
                if (ways == 0)
                    violations.Add($"receive kind '{name}' of {union} on {surface.Name} is neither mapped, listed nor excluded.");
                else if (ways > 1)
                    violations.Add($"receive kind '{name}' of {union} on {surface.Name} is covered more than one way; keep one.");
                if (isListed && compared.Contains(name))
                    violations.Add($"receive kind '{name}' of {union} on {surface.Name} is marked listed, but the dispatch compares it; map it to its own subtree.");
                if (isListed && !surface.ServerKinds.Contains(name))
                    violations.Add($"receive kind '{name}' of {union} on {surface.Name} is marked listed, but the contract does not list it.");
                if (exclusion?.Label == "beyond-contract" && surface.ServerKinds.Contains(name))
                    violations.Add($"receive kind '{name}' of {union} on {surface.Name} is excluded as beyond-contract, but the contract lists it; map it.");
            }
        }
    }

    private static string[] Mapping(JsonNode item) =>
        item["mapped"]?.AsArray().Select(id => (string)id!).ToArray() ?? [];

    private static void CheckMapping(SurfaceEntry surface, string[] mapping,
        Dictionary<(string Slug, string Id), SubtreeEntry> subtrees, string label, List<string> violations)
    {
        if (mapping.Length == 0) return;
        if (surface.Contract is null)
        {
            violations.Add($"{label} is mapped, but surface {surface.Name} has no contract.");
            return;
        }

        foreach (var id in mapping.Where(id => !subtrees.ContainsKey((surface.Contract, id))))
            violations.Add($"{label} maps to subtree '{id}', which {surface.Contract}/scope.json does not declare.");
    }

    private static ExclusionEntry? Excluded(List<ExclusionEntry> exclusions, string surface, string inventory, string message) =>
        exclusions.FirstOrDefault(item => item.Message == message && item.Surface == surface && item.Inventory == inventory);

    // ---------------------------------------------------------------- JSON helpers

    private static JsonNode? Walk(JsonNode? node, string[] segments, int index)
    {
        if (index == segments.Length) return node;
        switch (node)
        {
            case JsonObject map:
                // Try the shortest key first, then join later segments for a key that holds an unescaped '/'.
                var key = segments[index];
                for (var end = index; end < segments.Length; end++)
                {
                    if (end > index) key += "/" + segments[end];
                    if (map.TryGetPropertyValue(key, out var child))
                    {
                        var resolved = Walk(child, segments, end + 1);
                        if (resolved is not null || end + 1 == segments.Length && child is null) return resolved;
                    }
                }

                return null;
            case JsonArray array when int.TryParse(segments[index], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var position) && position < array.Count:
                return Walk(array[position], segments, index + 1);
            default:
                return null;
        }
    }

    private static string? StrippedSegment(JsonNode contract, string pointer)
    {
        var path = pointer.StartsWith('#') ? pointer[1..] : pointer;
        var segments = path.TrimStart('/').Split('/').Select(Unescape).ToArray();
        for (var length = segments.Length; length > 0; length--)
        {
            if (Walk(contract, segments[..(length - 1)], 0) is null) continue;
            var missing = segments[length - 1];
            return StrippedKeys.Contains(missing) || missing.StartsWith(StrippedPrefix, StringComparison.Ordinal) ? missing : null;
        }

        return null;
    }

    private static JsonNode? Dereference(JsonNode contract, JsonNode? node)
    {
        for (var depth = 0; depth < 32 && node is JsonObject map && map["$ref"] is JsonValue reference; depth++)
            node = Resolve(contract, reference.GetValue<string>());
        return node;
    }

    private static HashSet<string> Values(JsonNode? property)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (property is not JsonObject map) return values;
        if (map["const"] is JsonValue constant && constant.TryGetValue<string>(out var single)) values.Add(single);
        foreach (var value in map["enum"] as JsonArray ?? [])
        {
            if (value is JsonValue item && item.TryGetValue<string>(out var text)) values.Add(text);
        }

        return values;
    }

    private static string Unescape(string segment) => segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static JsonNode ReadJson(string path) =>
        JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidOperationException($"{path} holds JSON null.");
}
