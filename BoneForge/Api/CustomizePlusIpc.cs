using System.Security.Cryptography;
using System.Text;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace BoneForge.Api;

public sealed record CustomizePlusReportedProfile(
    bool HasActiveProfile,
    Guid? ProfileId,
    string ProfileName,
    int BoneCount);

public sealed record CustomizePlusOwnSettings(
    bool PluginEnabled,
    bool ApplyToNpcs,
    bool ApplyToNpcsInCutscenes,
    bool ApplyToLocalPlayer,
    bool ApplyToOtherPlayers,
    bool ApplyInCharacterWindow,
    bool ApplyInTryOn,
    bool ApplyInCards,
    bool ApplyInInspect,
    bool ApplyInLobby,
    Guid DefaultProfileId,
    Guid DefaultLocalPlayerProfileId);

/// <summary>
/// Full CustomizePlus IPC client (read + live change tracking + temporary profile injection + removal).
/// Supports live CustomizePlus.General / CustomizePlus.Profile IPC events & calls with disk fallback.
/// </summary>
public sealed class CustomizePlusIpc : IDisposable
{
    private readonly Configuration _config;
    private readonly IPluginLog _log;
    private readonly string _pluginConfigsDir;

    private readonly ICallGateSubscriber<(int, int)> _getApiVersion;
    private readonly ICallGateSubscriber<bool> _generalIsValid;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> _getActiveProfileId;
    private readonly ICallGateSubscriber<Guid, (int, string?)> _getProfileByUniqueId;
    private readonly ICallGateSubscriber<IList<(Guid UniqueId, string Name, string VirtualPath, List<(string Name, ushort WorldId, byte CharacterType, ushort CharacterSubType)> Characters, int Priority, bool IsEnabled)>> _getProfileList;
    private readonly ICallGateSubscriber<ushort, string, (int, Guid?)> _setTemporaryProfileOnCharacter;
    private readonly ICallGateSubscriber<ushort, int> _deleteTemporaryProfileOnCharacter;
    private readonly ICallGateSubscriber<Guid, int> _deleteTemporaryProfileByUniqueId;
    private readonly ICallGateSubscriber<ushort, Guid, object> _onProfileUpdateEvent;

    private readonly Dictionary<ushort, (long Tick, CustomizePlusReportedProfile Summary)> _reportedCache = [];
    private readonly Dictionary<Guid, (string Name, int BoneCount)> _profileMetaCache = [];
    private readonly Dictionary<Guid, string> _profileJsonCache = [];
    private readonly Dictionary<Guid, string> _rawIpcJsonCache = [];
    private readonly Dictionary<Guid, long> _enrichedDiskVersionById = [];
    private readonly Dictionary<Guid, string> _profileHashById = [];
    private readonly Dictionary<Guid, long> _profileRevisionById = [];
    private readonly Dictionary<Guid, JObject> _diskTemplatesCache = [];
    private readonly Dictionary<Guid, string> _diskFlattenedProfileJsonCache = [];
    private readonly Dictionary<Guid, JObject> _diskForkProfilePropsCache = [];
    private readonly Dictionary<Guid, Dictionary<string, JObject>> _diskForkBonePropsCache = [];
    private readonly List<CustomizePlusSavedProfileInfo> _diskSavedProfilesCache = [];
    private List<CustomizePlusSavedProfileInfo> _savedProfilesCache = [];
    private string _listSnapshotSignature = string.Empty;
    private long _lastProfileListFetchTick;
    private long _lastLiveSyncTick;
    private long _diskCacheVersion = 1;
    private long _loadedDiskCacheVersion;

    private CustomizePlusOwnSettings _ownSettings = new(
        true, true, true, true, true,
        true, true, true, true, true,
        Guid.Empty, Guid.Empty);
    private DateTime _lastOwnConfigWriteUtc = DateTime.MinValue;
    private long _lastOwnConfigCheckTick;

    private FileSystemWatcher? _profilesWatcher;
    private volatile bool _diskChangedPending;
    private volatile bool _ipcEventPending;
    private bool _profileUpdateSubscribed;

    public bool IsAvailable { get; private set; }
    public string ApiVersionText { get; private set; } = "Unavailable";
    public string LastError { get; private set; } = string.Empty;
    public long ProfilesRevision { get; private set; }

    public event Action<Guid?>? LiveProfilesChanged;

    public CustomizePlusIpc(IDalamudPluginInterface pluginInterface, Configuration config, IPluginLog log)
    {
        _config = config;
        _log = log;
        _pluginConfigsDir = pluginInterface.ConfigDirectory.Parent?.FullName ?? string.Empty;

        _getApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        _generalIsValid = pluginInterface.GetIpcSubscriber<bool>("CustomizePlus.General.IsValid");
        _getActiveProfileId = pluginInterface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        _getProfileByUniqueId = pluginInterface.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId");
        _getProfileList = pluginInterface.GetIpcSubscriber<IList<(Guid, string, string, List<(string, ushort, byte, ushort)>, int, bool)>>("CustomizePlus.Profile.GetList");
        _setTemporaryProfileOnCharacter = pluginInterface.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter");
        _deleteTemporaryProfileOnCharacter = pluginInterface.GetIpcSubscriber<ushort, int>("CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter");
        _deleteTemporaryProfileByUniqueId = pluginInterface.GetIpcSubscriber<Guid, int>("CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId");
        _onProfileUpdateEvent = pluginInterface.GetIpcSubscriber<ushort, Guid, object>("CustomizePlus.Profile.OnUpdate");

        TrySubscribeEvents();
        TryEnsureProfilesWatcher();
        RefreshAvailability();
    }

    private void TrySubscribeEvents()
    {
        if (_profileUpdateSubscribed)
            return;

        try
        {
            _onProfileUpdateEvent.Subscribe(OnProfileUpdateIpc);
            _profileUpdateSubscribed = true;
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus Profile.OnUpdate subscription deferred: {ex.Message}");
        }
    }

    private void OnProfileUpdateIpc(ushort objectIndex, Guid profileId)
    {
        _ipcEventPending = true;
        _reportedCache.Remove(objectIndex);
        if (profileId != Guid.Empty)
            _profileMetaCache.Remove(profileId);
        else
            _profileMetaCache.Clear();

        _lastProfileListFetchTick = 0;
        ProfilesRevision++;
        LiveProfilesChanged?.Invoke(profileId == Guid.Empty ? null : profileId);
    }

    private void TryEnsureProfilesWatcher()
    {
        if (_profilesWatcher is not null || string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return;

        var cpDir = Path.Combine(_pluginConfigsDir, "CustomizePlus");
        if (!Directory.Exists(cpDir))
            return;

        try
        {
            var watcher = new FileSystemWatcher(cpDir, "*.json")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            watcher.Changed += OnDiskProfileFilesChanged;
            watcher.Created += OnDiskProfileFilesChanged;
            watcher.Deleted += OnDiskProfileFilesChanged;
            watcher.Renamed += OnDiskProfileFilesChanged;
            watcher.EnableRaisingEvents = true;
            _profilesWatcher = watcher;
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus profiles watcher skipped: {ex.Message}");
        }
    }

    private void OnDiskProfileFilesChanged(object sender, FileSystemEventArgs e)
    {
        Interlocked.Increment(ref _diskCacheVersion);
        _diskChangedPending = true;
    }

    public void RefreshAvailability()
    {
        _reportedCache.Clear();
        _profileMetaCache.Clear();
        _profileJsonCache.Clear();
        _rawIpcJsonCache.Clear();
        _enrichedDiskVersionById.Clear();
        _lastProfileListFetchTick = 0;
        Interlocked.Increment(ref _diskCacheVersion);

        TrySubscribeEvents();
        TryEnsureProfilesWatcher();

        if (!_config.EnableCustomizePlusIntegration)
        {
            IsAvailable = false;
            ApiVersionText = "Disabled in Settings";
            LastError = string.Empty;
            return;
        }

        try
        {
            var (major, minor) = _getApiVersion.InvokeFunc();
            var isValid = true;
            try
            {
                isValid = _generalIsValid.InvokeFunc();
            }
            catch
            {
                // Older Customize+ builds without General.IsValid still expose GetApiVersion
            }

            IsAvailable = major > 0 && isValid;
            ApiVersionText = IsAvailable ? $"v{major}.{minor}" : $"v{major}.{minor} (Not Ready)";
            LastError = string.Empty;
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            ApiVersionText = "Not Installed / Inactive";
            LastError = ex.Message;
        }
    }

    public long GetProfileContentRevision(Guid uniqueId) =>
        uniqueId != Guid.Empty && _profileRevisionById.TryGetValue(uniqueId, out var rev) ? rev : 0L;

    public bool SyncLiveUpdatesIfDue(IReadOnlyCollection<Guid> watchedProfileIds)
    {
        if (!_config.EnableCustomizePlusIntegration)
            return false;

        var now = Environment.TickCount64;
        var eventTriggered = _ipcEventPending || _diskChangedPending;
        if (!_config.EnableCustomizePlusLiveSync && !eventTriggered)
            return false;

        // Avoid heavy IPC calls on every frame; debounce events to 250ms and background polls to 1500ms
        var minIntervalMs = eventTriggered ? 250 : 1500;
        if (now - _lastLiveSyncTick < minIntervalMs)
            return false;

        TryEnsureProfilesWatcher();
        _ipcEventPending = false;
        _diskChangedPending = false;
        _lastLiveSyncTick = now;

        if (!IsAvailable)
        {
            try
            {
                var (maj, _) = _getApiVersion.InvokeFunc();
                if (maj > 0)
                    RefreshAvailability();
            }
            catch
            {
                // Still offline; disk watcher fallback continues below
            }
        }

        var anyChanged = false;

        // 1. Lightweight profile header list check (avoids calling GetByUniqueId for every unreferenced profile)
        var oldSig = _listSnapshotSignature;
        var refreshedList = GetSavedProfiles(forceRefresh: true, refreshAllMetadata: false);
        if (!string.Equals(oldSig, _listSnapshotSignature, StringComparison.Ordinal))
            anyChanged = true;

        // 2. Poll JSON only for watched/assigned profile IDs and short-circuit on raw string match before hashing/parsing
        var checkIds = new HashSet<Guid>(watchedProfileIds.Where(id => id != Guid.Empty));
        foreach (var g in _config.CustomizePlusGroupAssignments)
        {
            if (g.ProfileId is { } pid && pid != Guid.Empty)
                checkIds.Add(pid);
            if (g.StashedProfileId is { } spid && spid != Guid.Empty)
                checkIds.Add(spid);
        }

        foreach (var uid in checkIds)
        {
            var freshJson = FetchProfileJsonRaw(uid);
            if (string.IsNullOrWhiteSpace(freshJson))
                continue;

            if (_profileJsonCache.TryGetValue(uid, out var prevRaw) &&
                string.Equals(prevRaw, freshJson, StringComparison.Ordinal))
            {
                continue;
            }

            var hash = ComputeStableHash(freshJson);
            _profileJsonCache[uid] = freshJson;
            if (!_profileHashById.TryGetValue(uid, out var prevHash) || !string.Equals(prevHash, hash, StringComparison.Ordinal))
            {
                _profileHashById[uid] = hash;
                _profileRevisionById[uid] = (_profileRevisionById.TryGetValue(uid, out var cur) ? cur : 0L) + 1L;
                UpdateMetaFromJson(uid, freshJson);
                anyChanged = true;
                LiveProfilesChanged?.Invoke(uid);
            }
        }

        // 3. Sync live profile names into saved group assignments cleanly
        if (refreshedList.Count > 0 && _config.CustomizePlusGroupAssignments.Count > 0)
        {
            var byId = refreshedList.ToDictionary(p => p.UniqueId, p => p.Name);
            foreach (var g in _config.CustomizePlusGroupAssignments)
            {
                if (g.ProfileId is { } pid && byId.TryGetValue(pid, out var newName) &&
                    !string.Equals(g.ProfileName, newName, StringComparison.Ordinal))
                {
                    g.ProfileName = newName;
                    anyChanged = true;
                }
                if (g.StashedProfileId is { } spid && byId.TryGetValue(spid, out var newStashName) &&
                    !string.Equals(g.StashedProfileName, newStashName, StringComparison.Ordinal))
                {
                    g.StashedProfileName = newStashName;
                    anyChanged = true;
                }
            }
        }

        if (anyChanged)
            ProfilesRevision++;

        return anyChanged;
    }

    public IReadOnlyList<CustomizePlusSavedProfileInfo> GetSavedProfiles(bool forceRefresh = false, bool refreshAllMetadata = true)
    {
        var now = Environment.TickCount64;
        var cacheWindowMs = _config.EnableCustomizePlusLiveSync ? 1800 : 3000;
        if (!forceRefresh && !_ipcEventPending && !_diskChangedPending && _savedProfilesCache.Count > 0 && now - _lastProfileListFetchTick < cacheWindowMs)
            return _savedProfilesCache;

        _lastProfileListFetchTick = now;
        var results = new List<CustomizePlusSavedProfileInfo>();

        if (_config.EnableCustomizePlusIntegration && IsAvailable)
        {
            try
            {
                var ipcList = _getProfileList.InvokeFunc();
                if (ipcList is not null)
                {
                    foreach (var item in ipcList)
                    {
                        var (_, boneCount) = ResolveProfileMetadata(item.UniqueId, forceRefresh: forceRefresh && refreshAllMetadata);
                        var chars = item.Characters?
                            .Select(c => new CustomizePlusCharacterTarget(
                                c.Name ?? string.Empty,
                                c.WorldId,
                                c.CharacterType,
                                c.CharacterSubType))
                            .ToList();

                        results.Add(new CustomizePlusSavedProfileInfo(
                            item.UniqueId,
                            string.IsNullOrWhiteSpace(item.Name) ? item.UniqueId.ToString("N")[..8] : item.Name.Trim(),
                            item.VirtualPath ?? string.Empty,
                            item.Priority,
                            item.IsEnabled,
                            chars?.Count ?? 0,
                            boneCount,
                            "IPC",
                            chars));
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"CustomizePlus GetList IPC fallback: {ex.Message}");
            }
        }

        if (results.Count == 0)
            results.AddRange(LoadSavedProfilesFromDisk());

        _savedProfilesCache = results
            .OrderByDescending(p => p.IsEnabled)
            .ThenByDescending(p => p.Priority)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _listSnapshotSignature = string.Join(";", _savedProfilesCache.Select(p =>
            $"{p.UniqueId:N}|{p.Name}|{p.VirtualPath}|{p.Priority}|{p.IsEnabled}|{p.CharacterCount}"));

        return _savedProfilesCache;
    }

    public string? GetProfileCharacterJson(Guid uniqueId, bool forceRefresh = false)
    {
        if (uniqueId == Guid.Empty)
            return null;

        if (!forceRefresh && _profileJsonCache.TryGetValue(uniqueId, out var cached))
            return cached;

        var raw = FetchProfileJsonRaw(uniqueId);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            _profileJsonCache[uniqueId] = raw;
            var hash = ComputeStableHash(raw);
            if (!_profileHashById.TryGetValue(uniqueId, out var oldHash) || !string.Equals(oldHash, hash, StringComparison.Ordinal))
            {
                _profileHashById[uniqueId] = hash;
                _profileRevisionById[uniqueId] = (_profileRevisionById.TryGetValue(uniqueId, out var cur) ? cur : 0L) + 1L;
            }
            UpdateMetaFromJson(uniqueId, raw);
        }
        return raw;
    }

    private string? FetchProfileJsonRaw(Guid uniqueId)
    {
        var diskVer = EnsureDiskCachesLoaded();

        if (_config.EnableCustomizePlusIntegration && IsAvailable)
        {
            try
            {
                var (code, json) = _getProfileByUniqueId.InvokeFunc(uniqueId);
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    if (_rawIpcJsonCache.TryGetValue(uniqueId, out var prevRawIpc) &&
                        string.Equals(prevRawIpc, json, StringComparison.Ordinal) &&
                        _enrichedDiskVersionById.TryGetValue(uniqueId, out var prevDiskVer) &&
                        prevDiskVer == diskVer &&
                        _profileJsonCache.TryGetValue(uniqueId, out var cachedFinal))
                    {
                        return cachedFinal;
                    }

                    var enriched = EnrichIpcJsonWithDiskForkExtensions(uniqueId, json);
                    _rawIpcJsonCache[uniqueId] = json;
                    _enrichedDiskVersionById[uniqueId] = diskVer;
                    return enriched;
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"CustomizePlus GetByUniqueId failed for {uniqueId}: {ex.Message}");
            }
        }

        return TryFindDiskProfileJson(uniqueId);
    }

    public (int ErrorCode, Guid? TempProfileId) SetTemporaryProfileOnCharacter(ushort objectIndex, string profileJson)
    {
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable || string.IsNullOrWhiteSpace(profileJson))
            return (-1, null);

        try
        {
            return _setTemporaryProfileOnCharacter.InvokeFunc(objectIndex, profileJson);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.Debug($"CustomizePlus SetTemporaryProfileOnCharacter failed on #{objectIndex}: {ex.Message}");
            return (-1, null);
        }
    }

    public int DeleteTemporaryProfileOnCharacter(ushort objectIndex, bool ignoreIntegrationToggle = false)
    {
        if ((!ignoreIntegrationToggle && !_config.EnableCustomizePlusIntegration) || !IsAvailable)
            return -1;

        try
        {
            return _deleteTemporaryProfileOnCharacter.InvokeFunc(objectIndex);
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus DeleteTemporaryProfileOnCharacter failed on #{objectIndex}: {ex.Message}");
            return -1;
        }
    }

    public int DeleteTemporaryProfileByUniqueId(Guid uniqueId, bool ignoreIntegrationToggle = false)
    {
        if ((!ignoreIntegrationToggle && !_config.EnableCustomizePlusIntegration) || !IsAvailable || uniqueId == Guid.Empty)
            return -1;

        try
        {
            return _deleteTemporaryProfileByUniqueId.InvokeFunc(uniqueId);
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus DeleteTemporaryProfileByUniqueId failed for {uniqueId}: {ex.Message}");
            return -1;
        }
    }

    public (int ErrorCode, Guid? ProfileId) GetActiveProfileIdWithCode(ushort objectIndex)
    {
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable)
            return (-1, null);
        try
        {
            return _getActiveProfileId.InvokeFunc(objectIndex);
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus GetActiveProfileId failed: {ex.Message}");
            return (-1, null);
        }
    }

    public Guid? GetActiveProfileId(ushort objectIndex)
    {
        var (code, id) = GetActiveProfileIdWithCode(objectIndex);
        return code == 0 ? id : null;
    }

    public CustomizePlusReportedProfile GetReportedProfileSummary(ushort objectIndex)
    {
        if (!_config.EnableCustomizePlusIntegration)
            return new CustomizePlusReportedProfile(false, null, "Disabled", 0);

        if (!IsAvailable)
            return new CustomizePlusReportedProfile(false, null, "Not Active", 0);

        var now = Environment.TickCount64;
        if (_reportedCache.TryGetValue(objectIndex, out var cached) && now - cached.Tick < 350)
            return cached.Summary;

        var id = GetActiveProfileId(objectIndex);
        CustomizePlusReportedProfile summary;
        if (id is null || id.Value == Guid.Empty)
        {
            summary = new CustomizePlusReportedProfile(false, null, "None", 0);
        }
        else
        {
            var (name, boneCount) = ResolveProfileMetadata(id.Value);
            summary = new CustomizePlusReportedProfile(true, id, name, boneCount);
        }

        if (_reportedCache.Count > 128)
            _reportedCache.Clear();
        _reportedCache[objectIndex] = (now, summary);
        return summary;
    }

    private (string Name, int BoneCount) ResolveProfileMetadata(Guid uniqueId, bool forceRefresh = false)
    {
        if (!forceRefresh && _profileMetaCache.TryGetValue(uniqueId, out var cached))
            return cached;

        var name = uniqueId.ToString("N")[..8];
        var boneCount = 0;

        try
        {
            string? json = null;
            if (!forceRefresh && _profileJsonCache.TryGetValue(uniqueId, out var cachedJson) && !string.IsNullOrWhiteSpace(cachedJson))
            {
                json = cachedJson;
            }
            else
            {
                json = FetchProfileJsonRaw(uniqueId);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    _profileJsonCache[uniqueId] = json;
                    var hash = ComputeStableHash(json);
                    if (!_profileHashById.TryGetValue(uniqueId, out var prevHash) || !string.Equals(prevHash, hash, StringComparison.Ordinal))
                    {
                        _profileHashById[uniqueId] = hash;
                        _profileRevisionById[uniqueId] = (_profileRevisionById.TryGetValue(uniqueId, out var cur) ? cur : 0L) + 1L;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(json))
                (name, boneCount) = ParseMetaFromJson(uniqueId, json);
        }
        catch
        {
            // Fall back to short GUID if CustomizePlus profile details aren't exposed
        }

        if (_profileMetaCache.Count > 1024)
            _profileMetaCache.Clear();
        var meta = (name, boneCount);
        _profileMetaCache[uniqueId] = meta;
        return meta;
    }

    private void UpdateMetaFromJson(Guid uniqueId, string json)
    {
        var meta = ParseMetaFromJson(uniqueId, json);
        if (_profileMetaCache.Count > 1024)
            _profileMetaCache.Clear();
        _profileMetaCache[uniqueId] = meta;
    }

    private static (string Name, int BoneCount) ParseMetaFromJson(Guid uniqueId, string json)
    {
        var name = uniqueId.ToString("N")[..8];
        var boneCount = 0;
        try
        {
            var obj = JObject.Parse(json);
            var parsedName = obj["Name"]?.ToString();
            if (!string.IsNullOrWhiteSpace(parsedName))
                name = parsedName.Trim();
            if (obj["Bones"] is JObject bonesObj)
                boneCount = bonesObj.Count;
        }
        catch
        {
            // Ignore malformed JSON
        }
        return (name, boneCount);
    }

    private long EnsureDiskCachesLoaded()
    {
        var targetVer = Volatile.Read(ref _diskCacheVersion);
        if (_loadedDiskCacheVersion == targetVer)
            return targetVer;

        _diskTemplatesCache.Clear();
        _diskFlattenedProfileJsonCache.Clear();
        _diskForkProfilePropsCache.Clear();
        _diskForkBonePropsCache.Clear();
        _diskSavedProfilesCache.Clear();

        if (!string.IsNullOrWhiteSpace(_pluginConfigsDir))
        {
            LoadDiskTemplatesIntoCache();

            var profilesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "profiles");
            if (Directory.Exists(profilesDir))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(profilesDir, "*.json", SearchOption.AllDirectories).Take(400))
                    {
                        try
                        {
                            var raw = File.ReadAllText(file);
                            var obj = JObject.Parse(raw);
                            if (!Guid.TryParse(obj["UniqueId"]?.ToString(), out var uid) || uid == Guid.Empty)
                                continue;

                            var name = obj["Name"]?.ToString()?.Trim();
                            if (string.IsNullOrWhiteSpace(name))
                                name = Path.GetFileNameWithoutExtension(file);
                            var virtualPath = obj["VirtualPath"]?.ToString() ?? string.Empty;
                            var priority = obj["Priority"]?.Value<int>() ?? 0;
                            var isEnabled = obj["Enabled"]?.Value<bool>() ?? obj["IsEnabled"]?.Value<bool>() ?? true;
                            var charTargets = ParseCharacterTargets(obj["Characters"] as JArray);

                            var flattenedObj = FlattenDiskProfileToObject(obj, _diskTemplatesCache);
                            var effectiveObj = flattenedObj ?? obj;
                            var effectiveRaw = flattenedObj is not null
                                ? flattenedObj.ToString(Newtonsoft.Json.Formatting.None)
                                : raw;
                            var boneCount = effectiveObj["Bones"] is JObject bones ? bones.Count : 0;

                            _diskFlattenedProfileJsonCache[uid] = effectiveRaw;
                            CacheDiskForkExtensions(uid, effectiveObj);

                            _diskSavedProfilesCache.Add(new CustomizePlusSavedProfileInfo(
                                uid,
                                name,
                                virtualPath,
                                priority,
                                isEnabled,
                                charTargets.Count,
                                boneCount,
                                "Disk",
                                charTargets));
                        }
                        catch
                        {
                            // Skip unreadable disk profile
                        }
                    }
                }
                catch
                {
                    // Ignore directory errors
                }
            }
        }

        _loadedDiskCacheVersion = targetVer;
        return targetVer;
    }

    private void CacheDiskForkExtensions(Guid uid, JObject diskObj)
    {
        JObject? topProps = null;
        foreach (var prop in diskObj.Properties())
        {
            if (prop.Name is "RigFixes" or "EnableRigFixes" or "ApplyRigFixes" or "BoneConstraints" or "Constraints" or "PropagationFalloff" or "Armature")
            {
                topProps ??= new JObject();
                topProps[prop.Name] = prop.Value.DeepClone();
            }
        }

        if (topProps is not null)
            _diskForkProfilePropsCache[uid] = topProps;

        if (diskObj["Bones"] is JObject diskBones)
        {
            Dictionary<string, JObject>? boneExtMap = null;
            foreach (var boneProp in diskBones.Properties())
            {
                if (boneProp.Value is not JObject diskBone)
                    continue;

                JObject? extraProps = null;
                foreach (var extProp in diskBone.Properties())
                {
                    if (extProp.Name is "Translation" or "Rotation" or "Scaling" or "ChildScaling" or "ChildScaleIndependent" or "ChildScalingIndependent" or "PropagateTranslation" or "PropagateRotation" or "PropagateScale" or "PropagateScaling")
                        continue;

                    extraProps ??= new JObject();
                    extraProps[extProp.Name] = extProp.Value.DeepClone();
                }

                if (extraProps is not null)
                {
                    boneExtMap ??= new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
                    boneExtMap[boneProp.Name] = extraProps;
                }
            }

            if (boneExtMap is not null)
                _diskForkBonePropsCache[uid] = boneExtMap;
        }
    }

    private List<CustomizePlusSavedProfileInfo> LoadSavedProfilesFromDisk()
    {
        EnsureDiskCachesLoaded();
        foreach (var item in _diskSavedProfilesCache)
        {
            if (!_profileJsonCache.ContainsKey(item.UniqueId) &&
                _diskFlattenedProfileJsonCache.TryGetValue(item.UniqueId, out var raw))
            {
                _profileJsonCache[item.UniqueId] = raw;
            }
        }
        return [.. _diskSavedProfilesCache];
    }

    private static List<CustomizePlusCharacterTarget> ParseCharacterTargets(JArray? arr)
    {
        var targets = new List<CustomizePlusCharacterTarget>();
        if (arr is null)
            return targets;

        foreach (var tok in arr)
        {
            if (tok is not JObject cObj)
                continue;

            var cName = cObj["Name"]?.ToString()?.Trim() ?? string.Empty;
            var worldId = cObj["WorldId"]?.Value<ushort>()
                ?? cObj["HomeWorld"]?.Value<ushort>()
                ?? 0;

            byte charType = 0;
            var typeTok = cObj["CharacterType"] ?? cObj["Type"] ?? cObj["ObjectKind"];
            if (typeTok is not null)
            {
                if (typeTok.Type == JTokenType.Integer)
                {
                    charType = typeTok.Value<byte>();
                }
                else
                {
                    charType = typeTok.ToString().Trim().ToLowerInvariant() switch
                    {
                        "player" => 1,
                        "owned" or "companion" or "mount" or "ornament" => 2,
                        "special" or "screenactor" => 3,
                        "npc" or "battlenpc" or "eventnpc" => 4,
                        "retainer" => 5,
                        _ => byte.TryParse(typeTok.ToString(), out var parsedType) ? parsedType : (byte)0,
                    };
                }
            }

            var subType = cObj["CharacterSubType"]?.Value<ushort>()
                ?? cObj["DataId"]?.Value<ushort>()
                ?? cObj["Kind"]?.Value<ushort>()
                ?? 0;

            targets.Add(new CustomizePlusCharacterTarget(cName, worldId, charType, subType));
        }

        return targets;
    }

    private void LoadDiskTemplatesIntoCache()
    {
        var templatesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "templates");
        if (!Directory.Exists(templatesDir))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(templatesDir, "*.json", SearchOption.AllDirectories).Take(500))
            {
                try
                {
                    var obj = JObject.Parse(File.ReadAllText(file));
                    if (Guid.TryParse(obj["UniqueId"]?.ToString(), out var tid) && tid != Guid.Empty)
                        _diskTemplatesCache[tid] = obj;
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static JObject? FlattenDiskProfileToObject(JObject profileObj, Dictionary<Guid, JObject> templatesById)
    {
        if (profileObj["Bones"] is JObject existingBones && existingBones.Count > 0)
            return null;

        if (profileObj["Templates"] is not JArray tplArr)
            return null;

        var disabled = new HashSet<Guid>();
        if (profileObj["DisabledTemplates"] is JArray disArr)
        {
            foreach (var d in disArr)
            {
                if (Guid.TryParse(d.ToString(), out var did))
                    disabled.Add(did);
            }
        }

        // Preserve all top-level fork extensions (RigFixes, BoneConstraints, Constraints, ChildScaling, Armature, Priority, etc.)
        var mergedProfile = (JObject)profileObj.DeepClone();
        var mergedBones = new JObject();
        foreach (var t in tplArr)
        {
            if (!Guid.TryParse(t.ToString(), out var tid) || disabled.Contains(tid))
                continue;
            if (!templatesById.TryGetValue(tid, out var tplObj))
                continue;

            // Inherit any template-level fork settings if not explicitly set on the profile itself
            foreach (var tplProp in tplObj.Properties())
            {
                if (tplProp.Name is "UniqueId" or "Name" or "VirtualPath" or "CreationDate" or "ModifiedDate" or "Bones" or "IsWriteProtected")
                    continue;
                mergedProfile.TryAdd(tplProp.Name, tplProp.Value.DeepClone());
            }

            if (tplObj["Bones"] is not JObject tplBones)
                continue;

            foreach (var prop in tplBones.Properties())
            {
                if (prop.Value is JObject bv)
                {
                    var clonedBone = (JObject)bv.DeepClone();
                    var indepTok = clonedBone["ChildScalingIndependent"] ?? clonedBone["ChildScaleIndependent"];
                    if (indepTok is not null)
                        clonedBone["ChildScaleIndependent"] = indepTok.DeepClone();
                    mergedBones[prop.Name] = clonedBone;
                }
                else
                {
                    mergedBones[prop.Name] = prop.Value.DeepClone();
                }
            }
        }

        mergedProfile["Bones"] = mergedBones;
        return mergedProfile;
    }

    private string EnrichIpcJsonWithDiskForkExtensions(Guid uniqueId, string ipcJson)
    {
        var hasTopProps = _diskForkProfilePropsCache.TryGetValue(uniqueId, out var topProps) && topProps.Count > 0;
        var hasBoneProps = _diskForkBonePropsCache.TryGetValue(uniqueId, out var boneExtMap) && boneExtMap.Count > 0;
        if (!hasTopProps && !hasBoneProps)
            return ipcJson;

        try
        {
            var ipcObj = JObject.Parse(ipcJson);
            var modified = false;

            if (hasTopProps && topProps is not null)
            {
                foreach (var prop in topProps.Properties())
                {
                    if (ipcObj.GetValue(prop.Name, StringComparison.OrdinalIgnoreCase) is null)
                    {
                        ipcObj[prop.Name] = prop.Value.DeepClone();
                        modified = true;
                    }
                }
            }

            if (hasBoneProps && boneExtMap is not null && ipcObj["Bones"] is JObject ipcBones)
            {
                foreach (var ipcBoneProp in ipcBones.Properties())
                {
                    if (ipcBoneProp.Value is not JObject ipcBone)
                        continue;
                    if (!boneExtMap.TryGetValue(ipcBoneProp.Name, out var extraProps))
                        continue;

                    foreach (var extProp in extraProps.Properties())
                    {
                        if (ipcBone.GetValue(extProp.Name, StringComparison.OrdinalIgnoreCase) is null)
                        {
                            ipcBone[extProp.Name] = extProp.Value.DeepClone();
                            modified = true;
                        }
                    }
                }
            }

            return modified ? ipcObj.ToString(Newtonsoft.Json.Formatting.None) : ipcJson;
        }
        catch
        {
            return ipcJson;
        }
    }

    public static string BuildLowPriorityTemporaryProfileJson(string profileJson, int priority = -10000)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return profileJson;

        try
        {
            var obj = JObject.Parse(profileJson);
            obj["Priority"] = priority;
            return obj.ToString(Newtonsoft.Json.Formatting.None);
        }
        catch
        {
            return profileJson;
        }
    }

    public CustomizePlusOwnSettings GetOwnSettings()
    {
        var now = Environment.TickCount64;
        if (!_ipcEventPending && !_diskChangedPending && now - _lastOwnConfigCheckTick < 1000)
            return _ownSettings;

        _lastOwnConfigCheckTick = now;
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return _ownSettings;

        var cfgPath = Path.Combine(_pluginConfigsDir, "CustomizePlus.json");
        if (!File.Exists(cfgPath))
            return _ownSettings;

        try
        {
            var writeUtc = File.GetLastWriteTimeUtc(cfgPath);
            if (writeUtc == _lastOwnConfigWriteUtc)
                return _ownSettings;

            _lastOwnConfigWriteUtc = writeUtc;
            var obj = JObject.Parse(File.ReadAllText(cfgPath));
            var rootSettings = obj["PluginEnabled"] is not null
                ? obj
                : obj["Settings"] as JObject ?? obj;

            var pluginEnabled = rootSettings["PluginEnabled"]?.Value<bool>()
                ?? rootSettings["Enabled"]?.Value<bool>()
                ?? true;

            var profAppObj = rootSettings["ProfileApplicationSettings"] as JObject;
            var autoAppObj = rootSettings["AutomaticProfileApplication"] as JObject;
            bool ReadSettingBool(string key, bool fallback) =>
                profAppObj?[key]?.Value<bool>()
                ?? autoAppObj?[key]?.Value<bool>()
                ?? rootSettings[key]?.Value<bool>()
                ?? fallback;

            var applyNpcs = ReadSettingBool("ApplyToNpcs", true);
            var applyCutsceneNpcs = ReadSettingBool("ApplyToNpcsInCutscenes", applyNpcs);
            var applyLocal = ReadSettingBool("ApplyToLocalPlayer", true);
            var applyOther = ReadSettingBool("ApplyToOtherPlayers", true);
            var applyCharWin = ReadSettingBool("ApplyInCharacterWindow", true);
            var applyTryOn = ReadSettingBool("ApplyInTryOn", true);
            var applyCards = ReadSettingBool("ApplyInCards", true);
            var applyInspect = ReadSettingBool("ApplyInInspect", true);
            var applyLobby = ReadSettingBool("ApplyInLobby", true);

            var defaultProfileRaw = (rootSettings["DefaultProfile"] ?? profAppObj?["DefaultProfile"] ?? autoAppObj?["DefaultProfile"])?.ToString();
            var defaultLocalRaw = (rootSettings["DefaultLocalPlayerProfile"] ?? profAppObj?["DefaultLocalPlayerProfile"] ?? autoAppObj?["DefaultLocalPlayerProfile"])?.ToString();
            Guid.TryParse(defaultProfileRaw, out var defaultProfileId);
            Guid.TryParse(defaultLocalRaw, out var defaultLocalProfileId);

            _ownSettings = new CustomizePlusOwnSettings(
                pluginEnabled,
                applyNpcs,
                applyCutsceneNpcs,
                applyLocal,
                applyOther,
                applyCharWin,
                applyTryOn,
                applyCards,
                applyInspect,
                applyLobby,
                defaultProfileId,
                defaultLocalProfileId);
        }
        catch
        {
            // Keep last valid Customize+ settings snapshot
        }

        return _ownSettings;
    }

    public bool IsActorAllowedByCustomizePlusSettings(LiveActorClassification actor)
    {
        if (!_config.EnableCustomizePlusIntegration)
            return false;

        var settings = GetOwnSettings();
        if (!settings.PluginEnabled)
            return false;

        switch (actor.SpecialScreen)
        {
            case SpecialScreenKind.Lobby:
                if (!settings.ApplyInLobby)
                    return false;
                break;
            case SpecialScreenKind.CharacterWindow:
                if (!settings.ApplyInCharacterWindow)
                    return false;
                break;
            case SpecialScreenKind.TryOn:
                if (!settings.ApplyInTryOn)
                    return false;
                break;
            case SpecialScreenKind.Cards:
                if (!settings.ApplyInCards)
                    return false;
                break;
            case SpecialScreenKind.Inspect:
                if (!settings.ApplyInInspect)
                    return false;
                break;
        }

        if (actor.IsLocalPlayer)
            return settings.ApplyToLocalPlayer;

        if (actor.IsPlayerCharacter)
            return settings.ApplyToOtherPlayers;

        if (!settings.ApplyToNpcs)
            return false;

        var isCutscene = !actor.IsClientObject && actor.ObjectIndex is >= 200 and < 240;
        if (isCutscene && !settings.ApplyToNpcsInCutscenes)
            return false;

        return true;
    }

    public bool TryFindNativeCustomizePlusProfileForActor(
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        out string matchedProfileName) =>
        TryFindNativeCustomizePlusProfileForActor(actor, worldId, baseId, out matchedProfileName, out _, rawActorName: null);

    public bool TryFindNativeCustomizePlusProfileForActor(
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        out string matchedProfileName,
        out Guid matchedProfileId,
        string? rawActorName = null)
    {
        matchedProfileName = string.Empty;
        matchedProfileId = Guid.Empty;
        if (!IsActorAllowedByCustomizePlusSettings(actor))
            return false;

        var settings = GetOwnSettings();
        var profiles = GetSavedProfiles();

        // Pass 1: Highest-priority enabled explicit named-character targets always win over wildcards/defaults/groups.
        foreach (var prof in profiles)
        {
            if (!prof.IsEnabled || prof.Characters is null || prof.Characters.Count == 0)
                continue;

            foreach (var target in prof.Characters)
            {
                if (IsCharacterTargetMatch(target, actor, worldId, baseId, rawActorName, allowWildcards: false))
                {
                    matchedProfileName = prof.Name;
                    matchedProfileId = prof.UniqueId;
                    return true;
                }
            }
        }

        // Pass 2: Customize+ default profiles (DefaultLocalPlayerProfile / DefaultProfile) and wildcard targets.
        if (actor.IsLocalPlayer && settings.DefaultLocalPlayerProfileId != Guid.Empty)
        {
            var defLocal = profiles.FirstOrDefault(p => p.UniqueId == settings.DefaultLocalPlayerProfileId && p.IsEnabled);
            if (defLocal is not null)
            {
                matchedProfileName = defLocal.Name;
                matchedProfileId = defLocal.UniqueId;
                return true;
            }
        }

        if (actor.IsPlayerCharacter && settings.DefaultProfileId != Guid.Empty)
        {
            var defProf = profiles.FirstOrDefault(p => p.UniqueId == settings.DefaultProfileId && p.IsEnabled);
            if (defProf is not null)
            {
                matchedProfileName = defProf.Name;
                matchedProfileId = defProf.UniqueId;
                return true;
            }
        }

        foreach (var prof in profiles)
        {
            if (!prof.IsEnabled || prof.Characters is null || prof.Characters.Count == 0)
                continue;

            foreach (var target in prof.Characters)
            {
                if (IsCharacterTargetMatch(target, actor, worldId, baseId, rawActorName, allowWildcards: true))
                {
                    matchedProfileName = prof.Name;
                    matchedProfileId = prof.UniqueId;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsCharacterTargetMatch(
        CustomizePlusCharacterTarget target,
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        string? rawActorName,
        bool allowWildcards)
    {
        if (string.IsNullOrWhiteSpace(target.Name))
            return false;

        var cleanTargetName = target.Name.Trim();
        var atIdx = cleanTargetName.IndexOf('@');
        if (atIdx > 0)
            cleanTargetName = cleanTargetName[..atIdx].Trim();

        var isWildcard = cleanTargetName is "Default" or "*" or "(All Players)" or "(All NPCs)";
        if (isWildcard)
        {
            if (!allowWildcards)
                return false;
            if (cleanTargetName.Equals("(All Players)", StringComparison.OrdinalIgnoreCase) && !actor.IsPlayerCharacter)
                return false;
            if (cleanTargetName.Equals("(All NPCs)", StringComparison.OrdinalIgnoreCase) && !actor.IsNpc)
                return false;
        }

        // Customize+ GetList() exposes Penumbra's IdentifierType in CharacterType:
        // 1 = Player, 2 = Owned (Minion/Mount/Ornament), 3 = Special (UI/ScreenActor), 4 = Npc (BattleNpc/EventNpc/Cutscene), 5 = Retainer
        if (target.ObjectKind is not 0 and not 255)
        {
            var kindMatched = target.ObjectKind switch
            {
                1 => actor.IsPlayerCharacter,
                2 => actor.IsMinion || actor.IsMount || actor.IsFashionAccessory
                     || actor.ObjectKind == ObjectKind.BattleNpc,
                3 => actor.SpecialScreen != SpecialScreenKind.None || actor.IsUntargetable || actor.IsPlayerCharacter,
                4 => actor.IsNpc || actor.ObjectKind is ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Cutscene,
                5 => actor.ObjectKind == ObjectKind.Retainer,
                _ => target.ObjectKind == (byte)actor.ObjectKind,
            };

            if (!kindMatched)
                return false;
        }

        // CharacterSubType from IPC carries ObjectKind byte (e.g. BattleNpc=2, EventNpc=3) or ushort.MaxValue (Any),
        // whereas disk JSON may carry a specific numeric DataId (> 20). Match accordingly without falsely rejecting named NPCs.
        if (target.DataId != 0 && target.DataId != ushort.MaxValue)
        {
            var actorKindByte = (ushort)(byte)actor.ObjectKind;
            var subMatchesKind = target.DataId == actorKindByte ||
                                 (actor.ObjectKind == ObjectKind.Cutscene && target.DataId is (ushort)ObjectKind.EventNpc or (ushort)ObjectKind.BattleNpc);
            var subMatchesBaseId = baseId != 0 && target.DataId == baseId;
            if (target.DataId <= 20)
            {
                if (!subMatchesKind && !subMatchesBaseId)
                    return false;
            }
            else if (baseId != 0 && !subMatchesBaseId)
            {
                return false;
            }
        }

        // Customize+ uses WorldId == ushort.MaxValue (65535) for "Any World"
        if (target.WorldId != 0 && target.WorldId != ushort.MaxValue && worldId != 0 && target.WorldId != worldId)
            return false;

        if (isWildcard)
            return true;

        return string.Equals(cleanTargetName, actor.Name, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(rawActorName) &&
                string.Equals(cleanTargetName, rawActorName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private string? TryFindDiskProfileJson(Guid uniqueId)
    {
        EnsureDiskCachesLoaded();
        return _diskFlattenedProfileJsonCache.TryGetValue(uniqueId, out var json) ? json : null;
    }

    private static string ComputeStableHash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes);
    }

    public void InvalidateProfilesCache()
    {
        _lastProfileListFetchTick = 0;
        _profileMetaCache.Clear();
        _profileJsonCache.Clear();
        _rawIpcJsonCache.Clear();
        _enrichedDiskVersionById.Clear();
        Interlocked.Increment(ref _diskCacheVersion);
        _ipcEventPending = true;
    }

    public void Dispose()
    {
        if (_profileUpdateSubscribed)
        {
            try { _onProfileUpdateEvent.Unsubscribe(OnProfileUpdateIpc); }
            catch { /* ignore */ }
            _profileUpdateSubscribed = false;
        }

        if (_profilesWatcher is not null)
        {
            _profilesWatcher.EnableRaisingEvents = false;
            _profilesWatcher.Dispose();
            _profilesWatcher = null;
        }

        _reportedCache.Clear();
        _profileMetaCache.Clear();
        _profileJsonCache.Clear();
        _rawIpcJsonCache.Clear();
        _enrichedDiskVersionById.Clear();
        _profileHashById.Clear();
        _profileRevisionById.Clear();
        _diskTemplatesCache.Clear();
        _diskFlattenedProfileJsonCache.Clear();
        _diskForkProfilePropsCache.Clear();
        _diskForkBonePropsCache.Clear();
        _diskSavedProfilesCache.Clear();
        _savedProfilesCache.Clear();
    }
}
