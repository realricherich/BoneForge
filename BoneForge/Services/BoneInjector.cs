using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace BoneForge.Services;

/// <summary>
/// Coordinates skeleton bone rule storage across active actors and catalog models.
/// </summary>
public sealed class BoneInjector(
    Configuration config,
    SkeletonService skeletonService,
    IObjectTable objectTable,
    IPluginLog log) : IDisposable
{
    private readonly Dictionary<uint, (int NativeCount, List<BoneInjectionRule> Rules)> _sessionRulesByObjectId = [];
    private readonly Dictionary<string, List<BoneInjectionRule>> _catalogRulesByModelId = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BoneInjectionRule> GetRulesForObject(IGameObject? obj)
    {
        if (obj is null) return [];

        var snap = skeletonService.InspectActor(obj);
        if (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var sessionEntry))
        {
            if (snap is not null)
            {
                var nativeCount = snap.Bones.Count(b => !b.IsInjected);
                if (nativeCount != sessionEntry.NativeCount)
                {
                    _sessionRulesByObjectId.Remove(obj.EntityId);
                }
                else
                {
                    return sessionEntry.Rules;
                }
            }
            else
            {
                return sessionEntry.Rules;
            }
        }

        var rules = EnsureAutoRulesForActor(obj, snap);
        return rules ?? (IReadOnlyList<BoneInjectionRule>)[];
    }

    public unsafe void InvalidateActorRules(nint actorAddress)
    {
        if (actorAddress == nint.Zero)
            return;

        var chara = (Character*)actorAddress;
        var entityId = chara->GameObject.EntityId;
        if (entityId != 0)
            _sessionRulesByObjectId.Remove(entityId);
        skeletonService.ClearActorState(actorAddress);
    }

    public void ApplyDefaultBonesForInjectedActor(
        nint actorAddress,
        byte race,
        byte sex,
        byte bodyType,
        bool wasConvertedNonHuman)
    {
        _ = race;
        _ = bodyType;

        if (actorAddress == nint.Zero)
            return;

        var obj = FindObjectByAddress(actorAddress);
        if (obj is null)
            return;

        _sessionRulesByObjectId.Remove(obj.EntityId);
        if (wasConvertedNonHuman)
            skeletonService.ClearActorState(actorAddress);

        var snap = skeletonService.InspectActor(obj);
        if (snap is null || snap.Bones.Count == 0)
            return;

        var nativeCount = snap.Bones.Count(b => !b.IsInjected);
        var nativeSet = snap.Bones
            .Where(b => !b.IsInjected)
            .Select(b => b.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var actorName = obj.Name.TextValue;
        var matchedProfile = FindMatchingProfile(actorName, snap.ModelId);
        List<BoneInjectionRule> rules;

        if (matchedProfile is { AutoApplyOnLoad: true })
        {
            rules = matchedProfile.Rules.Select(r => r.Clone()).ToList();
        }
        else
        {
            var defaultPack = BodyModPacks.GetDefaultPackForSex(sex);
            rules = defaultPack.Bones
                .Where(b => !nativeSet.Contains(b.BoneName))
                .Select(b => b.Clone())
                .ToList();
        }

        AppendMissingUniversalFacialBones(rules, nativeSet);

        if (rules.Count > 0)
        {
            _sessionRulesByObjectId[obj.EntityId] = (nativeCount, rules);
            skeletonService.ApplyRulesToActor(obj, rules);
        }
    }

    private IGameObject? FindObjectByAddress(nint actorAddress)
    {
        foreach (var o in objectTable)
        {
            if (o is not null && o.Address == actorAddress)
                return o;
        }

        try
        {
            return objectTable.CreateObjectReference(actorAddress);
        }
        catch
        {
            return null;
        }
    }

    private static unsafe bool TryGetHumanDrawObjectSex(IGameObject obj, out byte sex)
    {
        sex = 1;
        if (obj.Address == nint.Zero)
            return false;

        var chara = (Character*)obj.Address;
        var drawObj = chara->GameObject.DrawObject;
        if (drawObj != null &&
            drawObj->GetObjectType() == ObjectType.CharacterBase &&
            ((CharacterBase*)drawObj)->GetModelType() == CharacterBase.ModelType.Human)
        {
            sex = ((Human*)drawObj)->Customize.Sex;
            return true;
        }

        return false;
    }

    private List<BoneInjectionRule>? EnsureAutoRulesForActor(IGameObject obj, ActorSkeletonSnapshot? existingSnap = null)
    {
        var snap = existingSnap ?? skeletonService.InspectActor(obj);
        if (snap is null || snap.Bones.Count == 0)
            return null;

        var nativeCount = snap.Bones.Count(b => !b.IsInjected);
        if (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var existing))
        {
            if (existing.NativeCount == nativeCount)
                return existing.Rules;
            _sessionRulesByObjectId.Remove(obj.EntityId);
        }

        var actorName = obj.Name.TextValue;
        var matchedProfile = FindMatchingProfile(actorName, snap.ModelId);
        var nativeSet = snap.Bones.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<BoneInjectionRule> rules;

        if (matchedProfile is { AutoApplyOnLoad: true })
        {
            rules = matchedProfile.Rules.Select(r => r.Clone()).ToList();
        }
        else if (TryGetHumanDrawObjectSex(obj, out var sex))
        {
            var defaultPack = BodyModPacks.GetDefaultPackForSex(sex);
            rules = defaultPack.Bones
                .Where(b => !nativeSet.Contains(b.BoneName))
                .Select(b => b.Clone())
                .ToList();
        }
        else
        {
            var bossMatch = BodyModPacks.BossPresets.FirstOrDefault(b =>
                (snap.ModelId > 0 && b.DefaultModelId == snap.ModelId) ||
                (!string.IsNullOrWhiteSpace(actorName) &&
                 actorName.Contains(CleanActorMatchName(b.DisplayName), StringComparison.OrdinalIgnoreCase)));

            if (bossMatch is not null)
            {
                rules = bossMatch.RecommendedRules.Select(r => r.Clone()).ToList();
            }
            else
            {
                var demiMatch = DemihumanCatalog.Entries.FirstOrDefault(d =>
                    (snap.ModelId > 0 && d.ModelCharaId == snap.ModelId) ||
                    (!string.IsNullOrWhiteSpace(actorName) &&
                     actorName.Contains(CleanActorMatchName(d.Name), StringComparison.OrdinalIgnoreCase)));

                if (demiMatch is not null)
                {
                    rules = demiMatch.HumanConversionRules.Select(r => r.Clone()).ToList();
                }
                else
                {
                    var defaultPack = BodyModPacks.GetDefaultPackForSex(1);
                    rules = defaultPack.Bones
                        .Where(b => !nativeSet.Contains(b.BoneName))
                        .Select(b => b.Clone())
                        .ToList();
                }
            }
        }

        AppendMissingUniversalFacialBones(rules, nativeSet);

        if (rules.Count > 0)
        {
            _sessionRulesByObjectId[obj.EntityId] = (nativeCount, rules);
            return rules;
        }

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
        AppendMissingUniversalFacialBones(list);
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
        AppendMissingUniversalFacialBones(list);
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
        AppendMissingUniversalFacialBones(list);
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
        var snap = skeletonService.InspectActor(obj);
        var nativeSet = snap?.Bones.Where(b => !b.IsInjected).Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AppendMissingUniversalFacialBones(list, nativeSet);
        var nativeCount = snap is not null
            ? snap.Bones.Count(b => !b.IsInjected)
            : (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var prev) ? prev.NativeCount : 0);
        _sessionRulesByObjectId[obj.EntityId] = (nativeCount, list);
    }

    public void AddOrMergeRules(IGameObject obj, IEnumerable<BoneInjectionRule> incomingRules, bool overwriteExisting)
    {
        var snap = skeletonService.InspectActor(obj);
        if (!_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var entry))
        {
            var nativeCount = snap?.Bones.Count(b => !b.IsInjected) ?? 0;
            entry = (nativeCount, []);
            _sessionRulesByObjectId[obj.EntityId] = entry;
        }

        MergeRulesIntoList(entry.Rules, incomingRules, overwriteExisting);
        var nativeSet = snap?.Bones.Where(b => !b.IsInjected).Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AppendMissingUniversalFacialBones(entry.Rules, nativeSet);
    }

    private static void AppendMissingUniversalFacialBones(
        List<BoneInjectionRule> rules,
        HashSet<string>? nativeSet = null)
    {
        var existing = rules.Select(r => r.BoneName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var facial in BodyModPacks.UniversalFacialBones)
        {
            if (nativeSet is not null && nativeSet.Contains(facial.BoneName))
                continue;
            if (existing.Add(facial.BoneName))
                rules.Add(facial.Clone());
        }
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
        if (_sessionRulesByObjectId.TryGetValue(obj.EntityId, out var entry))
            entry.Rules.RemoveAll(r => r.Id == ruleId);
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
    }

    public void OnFrameworkUpdate()
    {
        if (!config.AutoApplyEnabled)
            return;

        foreach (var obj in objectTable)
        {
            if (obj is null) continue;

            var rules = EnsureAutoRulesForActor(obj);
            if (rules is { Count: > 0 })
                skeletonService.ApplyRulesToActor(obj, rules);
        }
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
                skeletonService.ClearActorState(obj.Address);
        }

        _sessionRulesByObjectId.Clear();
        _catalogRulesByModelId.Clear();
        log.Debug("BoneInjector disposed.");
    }
}
