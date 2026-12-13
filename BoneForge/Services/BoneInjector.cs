using BoneForge.Ipc;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

namespace BoneForge.Services;

/// <summary>
/// Coordinates per-frame skeleton augmentation across active actors and selected catalog models,
/// and pushes CustomizePlus-compatible temporary profiles via IPC whenever rules change.
/// </summary>
public sealed class BoneInjector(
    Configuration config,
    SkeletonService skeletonService,
    CustomizePlusIpc cplusIpc,
    IObjectTable objectTable,
    IPluginLog log) : IDisposable
{
    private readonly Dictionary<uint, List<BoneInjectionRule>> _sessionRulesByObjectId = [];
    private readonly Dictionary<string, List<BoneInjectionRule>> _catalogRulesByModelId = new(StringComparer.OrdinalIgnoreCase);
    private bool _cplusSyncDirty;

    public IReadOnlyList<BoneInjectionRule> GetRulesForObject(IGameObject? obj)
    {
        if (obj is null) return [];

        if (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var sessionRules))
            return sessionRules;

        var rules = EnsureAutoRulesForActor(obj);
        return rules ?? (IReadOnlyList<BoneInjectionRule>)[];
    }

    private List<BoneInjectionRule>? EnsureAutoRulesForActor(IGameObject obj)
    {
        if (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var existing))
            return existing;

        if (_checkedNoMatchEntityIds.Contains(obj.EntityId))
            return null;

        var actorName = obj.Name.TextValue;
        var matchedProfile = FindMatchingProfile(actorName, 0);
        ActorSkeletonSnapshot? snap = null;
        if (matchedProfile is null)
        {
            snap = skeletonService.InspectActor(obj);
            if (snap is not null)
                matchedProfile = FindMatchingProfile(snap.ActorName, snap.ModelId);
        }

        if (matchedProfile is { AutoApplyOnLoad: true })
        {
            var cloned = matchedProfile.Rules.Select(r => r.Clone()).ToList();
            _sessionRulesByObjectId[obj.EntityId] = cloned;
            _cplusSyncDirty = true;
            return cloned;
        }

        // Automatic bone injection for Demi-Humans, Bosses, and Human/NPC actors (strictly bone-only, never triggers Body Mod swap)
        snap ??= skeletonService.InspectActor(obj);
        var modelId = snap?.ModelId ?? 0;

        var bossMatch = BodyModPacks.BossPresets.FirstOrDefault(b =>
            (modelId > 0 && b.DefaultModelId == modelId) ||
            (!string.IsNullOrWhiteSpace(actorName) &&
             actorName.Contains(CleanActorMatchName(b.DisplayName), StringComparison.OrdinalIgnoreCase)));
        if (bossMatch is not null)
        {
            var autoBoss = bossMatch.RecommendedRules.Select(r => r.Clone()).ToList();
            _sessionRulesByObjectId[obj.EntityId] = autoBoss;
            _cplusSyncDirty = true;
            return autoBoss;
        }

        var demiMatch = DemihumanCatalog.Entries.FirstOrDefault(d =>
            (modelId > 0 && d.ModelCharaId == modelId) ||
            (!string.IsNullOrWhiteSpace(actorName) &&
             actorName.Contains(CleanActorMatchName(d.Name), StringComparison.OrdinalIgnoreCase)));
        if (demiMatch is not null)
        {
            var autoDemi = demiMatch.HumanConversionRules.Select(r => r.Clone()).ToList();
            _sessionRulesByObjectId[obj.EntityId] = autoDemi;
            _cplusSyncDirty = true;
            return autoDemi;
        }

        if (snap is not null && snap.Bones.Count > 0)
        {
            var nativeSet = snap.Bones.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var autoMissing = BodyModPacks.ModPacks[0].Bones
                .Where(b => !nativeSet.Contains(b.BoneName))
                .Select(b => b.Clone())
                .ToList();

            if (autoMissing.Count > 0)
            {
                _sessionRulesByObjectId[obj.EntityId] = autoMissing;
                _cplusSyncDirty = true;
                return autoMissing;
            }
        }

        if (_checkedNoMatchEntityIds.Count > 2048)
            _checkedNoMatchEntityIds.Clear();
        _checkedNoMatchEntityIds.Add(obj.EntityId);
        return null;
    }

    private static string CleanActorMatchName(string displayName)
    {
        var paren = displayName.IndexOf('(');
        var slash = displayName.IndexOf('/');
        var cut = paren > 0 && slash > 0 ? Math.Min(paren, slash)
            : paren > 0 ? paren
            : slash;
        return (cut > 0 ? displayName[..cut] : displayName).Trim();
    }

    public IReadOnlyList<BoneInjectionRule> GetRulesForCatalogModel(
        string catalogId,
        IEnumerable<BoneInjectionRule>? defaultSeed = null)
    {
        if (_catalogRulesByModelId.TryGetValue(catalogId, out var existing))
            return existing;

        var list = defaultSeed is not null
            ? defaultSeed.Select(r => r.Clone()).ToList()
            : [];
        _catalogRulesByModelId[catalogId] = list;
        return list;
    }

    public void ReplaceRulesForCatalogModel(
        string catalogId,
        IEnumerable<BoneInjectionRule> incomingRules)
    {
        var list = incomingRules
            .GroupBy(r => r.BoneName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().Clone())
            .ToList();
        _catalogRulesByModelId[catalogId] = list;
    }

    public void AddOrMergeRulesForCatalogModel(
        string catalogId,
        IEnumerable<BoneInjectionRule> incomingRules,
        bool overwriteExisting)
    {
        if (!_catalogRulesByModelId.TryGetValue(catalogId, out var list))
        {
            list = [];
            _catalogRulesByModelId[catalogId] = list;
        }

        MergeRulesIntoList(list, incomingRules, overwriteExisting);
    }

    public void RemoveRuleForCatalogModel(string catalogId, Guid ruleId)
    {
        if (_catalogRulesByModelId.TryGetValue(catalogId, out var list))
            list.RemoveAll(r => r.Id == ruleId);
    }

    public void ReplaceRules(IGameObject obj, IEnumerable<BoneInjectionRule> incomingRules)
    {
        var list = incomingRules
            .GroupBy(r => r.BoneName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().Clone())
            .ToList();
        _sessionRulesByObjectId[obj.EntityId] = list;
        _cplusSyncDirty = true;
    }

    public void AddOrMergeRules(IGameObject obj, IEnumerable<BoneInjectionRule> incomingRules, bool overwriteExisting)
    {
        if (!_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var list))
        {
            list = [];
            _sessionRulesByObjectId[obj.EntityId] = list;
        }

        MergeRulesIntoList(list, incomingRules, overwriteExisting);
        _cplusSyncDirty = true;
    }

    private static void MergeRulesIntoList(
        List<BoneInjectionRule> list,
        IEnumerable<BoneInjectionRule> incomingRules,
        bool overwriteExisting)
    {
        foreach (var incoming in incomingRules)
        {
            var existingIdx = list.FindIndex(r =>
                string.Equals(r.BoneName, incoming.BoneName, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                if (overwriteExisting)
                    list[existingIdx] = incoming.Clone();
            }
            else
            {
                list.Add(incoming.Clone());
            }
        }
    }

    public void RemoveRule(IGameObject obj, Guid ruleId)
    {
        if (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var list))
        {
            list.RemoveAll(r => r.Id == ruleId);
            _cplusSyncDirty = true;
        }
    }

    public void SaveProfileForActor(IGameObject obj, uint modelId)
    {
        var rules = GetRulesForObject(obj);
        SaveProfileCore(obj.Name.TextValue, modelId, rules);
    }

    public void SaveProfileForCatalogModel(string displayName, uint modelId, IReadOnlyList<BoneInjectionRule> rules)
    {
        SaveProfileCore(displayName, modelId, rules);
    }

    private void SaveProfileCore(string name, uint modelId, IReadOnlyList<BoneInjectionRule> rules)
    {
        var existing = FindMatchingProfile(name, modelId);

        if (existing is not null)
        {
            existing.Rules = rules.Select(r => r.Clone()).ToList();
        }
        else
        {
            config.Profiles.Add(new ActorBoneProfile
            {
                ProfileName = string.IsNullOrWhiteSpace(name) ? $"Model_{modelId}" : name,
                ActorNamePattern = name,
                ModelId = modelId,
                AutoApplyOnLoad = true,
                Rules = rules.Select(r => r.Clone()).ToList(),
            });
        }
        _checkedNoMatchEntityIds.Clear();
    }

    public void MarkDirty() => _cplusSyncDirty = true;

    private readonly HashSet<uint> _checkedNoMatchEntityIds = [];

    public void OnFrameworkUpdate()
    {
        if (!config.AutoApplyEnabled)
            return;

        foreach (var obj in objectTable)
        {
            if (obj is null) continue;

            var rules = EnsureAutoRulesForActor(obj);

            if (rules is { Count: > 0 })
            {
                skeletonService.ApplyRulesToActor(obj, rules);

                if (_cplusSyncDirty && config.AutoPushCustomizePlusIpc && cplusIpc.IsAvailable)
                {
                    cplusIpc.PushTemporaryProfile((ushort)obj.ObjectIndex, obj.Name.TextValue, rules);
                }
            }
        }

        _cplusSyncDirty = false;
    }

    public (bool Success, string Message, string Json) PushToCustomizePlusNow(IGameObject obj)
    {
        var rules = GetRulesForObject(obj);
        var (ok, guid, json) = cplusIpc.PushTemporaryProfile((ushort)obj.ObjectIndex, obj.Name.TextValue, rules);
        return ok
            ? (true, $"Pushed temporary profile {guid} to CustomizePlus for {obj.Name.TextValue}.", json)
            : (false, $"CustomizePlus IPC unavailable ({cplusIpc.LastError}). Profile JSON generated for manual import.", json);
    }

    public (bool Success, string Message, string Json) PushCatalogRulesToCustomizePlus(
        IGameObject obj,
        IReadOnlyList<BoneInjectionRule> rules)
    {
        var (ok, guid, json) = cplusIpc.PushTemporaryProfile((ushort)obj.ObjectIndex, obj.Name.TextValue, rules);
        return ok
            ? (true, $"Pushed temporary profile {guid} to CustomizePlus for {obj.Name.TextValue}.", json)
            : (false, $"CustomizePlus IPC unavailable ({cplusIpc.LastError}). Profile JSON generated for manual import.", json);
    }

    private ActorBoneProfile? FindMatchingProfile(string actorName, uint modelId)
    {
        return config.Profiles.FirstOrDefault(p =>
            (modelId > 0 && p.ModelId == modelId) ||
            (!string.IsNullOrWhiteSpace(p.ActorNamePattern) &&
             actorName.Contains(p.ActorNamePattern, StringComparison.OrdinalIgnoreCase)));
    }

    public void Dispose()
    {
        foreach (var obj in objectTable)
        {
            if (obj is not null)
            {
                skeletonService.ClearActorState(obj.Address);
                if (cplusIpc.IsAvailable)
                    cplusIpc.ClearTemporaryProfile((ushort)obj.ObjectIndex);
            }
        }

        _sessionRulesByObjectId.Clear();
        _catalogRulesByModelId.Clear();
        log.Debug("BoneInjector disposed.");
    }
}
