using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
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

public sealed record CustomizePlusEditorTarget(
    byte IdentifierType,
    byte ObjectKind,
    ushort IndexOrWorld,
    uint DataId,
    string Name);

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
/// Reads Customize+ saved profiles & ordered templates directly (live Customize+ ProfileManager -> disk v6 templates -> IPC fallback)
/// and inspects live Customize+ TemplateEditorManager, ArmatureManager, and CutsceneService state.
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
    private readonly ICallGateSubscriber<Guid, (int, List<(Guid UniqueId, string Name, List<(string Name, Vector3 Translation, Vector3 Rotation, Vector3 Scale, bool PropagateTranslation, bool PropagateRotation, bool PropagateScale, Vector3 ChildScale, bool ChildScaleIndependent)> Bones, bool IsEnabled)>?)> _getProfileTemplates;
    private readonly ICallGateSubscriber<IList<(Guid UniqueId, string Name, string VirtualPath, List<(string Name, ushort WorldId, byte CharacterType, ushort CharacterSubType)> Characters, int Priority, bool IsEnabled)>> _getProfileList;
    private readonly ICallGateSubscriber<ushort, int> _deleteTemporaryProfileOnCharacter;
    private readonly ICallGateSubscriber<Guid, int> _deleteTemporaryProfileByUniqueId;
    private readonly ICallGateSubscriber<ushort, Guid, object> _onProfileUpdateEvent;

    private readonly Dictionary<ushort, (long Tick, CustomizePlusReportedProfile Summary)> _reportedCache = [];
    private readonly Dictionary<Guid, (string Name, int BoneCount)> _profileMetaCache = [];
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _profileBoneMapCache = [];
    private readonly Dictionary<Guid, string> _profileHashById = [];
    private readonly Dictionary<Guid, long> _profileRevisionById = [];
    private readonly Dictionary<Guid, JObject> _diskTemplatesCache = [];
    private readonly Dictionary<Guid, JObject> _diskProfilesCache = [];
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _diskBoneMapCache = [];
    private readonly List<CustomizePlusSavedProfileInfo> _diskSavedProfilesCache = [];
    private List<CustomizePlusSavedProfileInfo> _savedProfilesCache = [];
    private string _listSnapshotSignature = string.Empty;
    private long _lastProfileListFetchTick;
    private long _lastLiveSyncTick;
    private long _diskCacheVersion = 1;
    private long _loadedDiskCacheVersion;
    private long _profileBoneMapCacheDiskVer;
    private bool _getProfileTemplatesUnavailable;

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

    // Reflection caches into Customize+'s AssemblyLoadContext
    private WeakReference<AssemblyLoadContext>? _cplusAlcRef;
    private long _lastServiceResolveAttemptTick;

    private readonly record struct MemberAccessor(PropertyInfo? Property, FieldInfo? Field)
    {
        public bool IsValid => Property is not null || Field is not null;

        public object? GetValue(object? target)
        {
            if (target is null)
                return null;
            if (Property is not null)
                return Property.GetValue(target);
            if (Field is not null)
                return Field.GetValue(target);
            return null;
        }
    }

    // TemplateEditorManager
    private object? _editorManagerObj;
    private MemberAccessor _edIsActive;
    private MemberAccessor _edIsPaused;
    private MemberAccessor _edProfile;
    private MemberAccessor _edCharacter;
    private MemberAccessor _edProfUniqueId;
    private MemberAccessor _edProfEnabled;
    private MemberAccessor _edProfChars;

    // ProfileManager & TemplateManager
    private object? _profileManagerObj;
    private MemberAccessor _pmProfiles;
    private object? _templateManagerObj;
    private MemberAccessor _tmTemplates;
    private MemberAccessor _cpProfUniqueId;
    private MemberAccessor _cpProfName;
    private MemberAccessor _cpProfEnabled;
    private MemberAccessor _cpProfType;
    private MemberAccessor _cpProfTemplates;
    private MemberAccessor _cpProfDisabledTemplates;
    private MemberAccessor _cpProfEnabledTemplates;
    private MethodInfo? _cpProfIsTemplateEnabledMethod;
    private MethodInfo? _cpProfIsTemplateDisabledMethod;
    private MemberAccessor _cpTplUniqueId;
    private MemberAccessor _cpTplBones;
    private MemberAccessor _cpTplEnabled;
    private MemberAccessor _cpTplDisabled;
    private MemberAccessor _cpWrapTemplate;
    private MemberAccessor _cpWrapTemplateId;
    private MemberAccessor _cpWrapEnabled;
    private MemberAccessor _cpWrapDisabled;
    private MemberAccessor _cpBtTrans;
    private MemberAccessor _cpBtRot;
    private MemberAccessor _cpBtScale;
    private MemberAccessor _cpBtChildScale;
    private MemberAccessor _cpBtPropTrans;
    private MemberAccessor _cpBtPropRot;
    private MemberAccessor _cpBtPropScale;
    private MemberAccessor _cpBtChildIndep;

    // CutsceneService
    private object? _cutsceneServiceObj;
    private MethodInfo? _csGetParentIdxMethod;

    // ArmatureManager
    private object? _armatureManagerObj;
    private MemberAccessor _amArmatures;
    private MemberAccessor _armProfile;
    private MemberAccessor _armActorId;
    private MemberAccessor _armIsBuilt;
    private MemberAccessor _armIsVisible;
    private MemberAccessor _armIsPendingRebind;

    // ActorIdentifier
    private FieldInfo? _aidTypeField;
    private PropertyInfo? _aidTypeProp;
    private FieldInfo? _aidKindField;
    private PropertyInfo? _aidKindProp;
    private FieldInfo? _aidHomeWorldField;
    private PropertyInfo? _aidHomeWorldProp;
    private FieldInfo? _aidIndexField;
    private PropertyInfo? _aidIndexProp;
    private FieldInfo? _aidRetainerField;
    private PropertyInfo? _aidRetainerProp;
    private FieldInfo? _aidDataIdField;
    private PropertyInfo? _aidDataIdProp;
    private FieldInfo? _aidPlayerNameField;
    private PropertyInfo? _aidPlayerNameProp;
    private MethodInfo? _aidToNameMethod;
    private FieldInfo? _worldIdInnerField;
    private PropertyInfo? _worldIdInnerProp;
    private FieldInfo? _objIdxInnerField;
    private PropertyInfo? _objIdxInnerProp;
    private FieldInfo? _npcIdInnerField;
    private PropertyInfo? _npcIdInnerProp;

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
        _getProfileTemplates = pluginInterface.GetIpcSubscriber<Guid, (int, List<(Guid, string, List<(string, Vector3, Vector3, Vector3, bool, bool, bool, Vector3, bool)>, bool)>?)>("CustomizePlus.Profile.GetTemplates");
        _getProfileList = pluginInterface.GetIpcSubscriber<IList<(Guid, string, string, List<(string, ushort, byte, ushort)>, int, bool)>>("CustomizePlus.Profile.GetList");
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
        {
            _profileMetaCache.Remove(profileId);
            _profileBoneMapCache.Remove(profileId);
        }
        else
        {
            _profileMetaCache.Clear();
            _profileBoneMapCache.Clear();
        }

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
        _profileBoneMapCache.Clear();
        _lastProfileListFetchTick = 0;
        _getProfileTemplatesUnavailable = false;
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

    public bool SyncLiveUpdatesIfDue(IReadOnlyCollection<Guid> watchedProfileIds, bool force = false)
    {
        if (!_config.EnableCustomizePlusIntegration)
            return false;

        var now = Environment.TickCount64;
        var eventTriggered = _ipcEventPending || _diskChangedPending;
        if (!force && !_config.EnableCustomizePlusLiveSync && !eventTriggered)
            return false;

        var minIntervalMs = eventTriggered ? 200 : 1200;
        if (!force && now - _lastLiveSyncTick < minIntervalMs)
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

        _ = GetOwnSettings(forceRefresh: force);

        var oldSig = _listSnapshotSignature;
        var refreshedList = GetSavedProfiles(forceRefresh: true, refreshAllMetadata: false);
        if (!string.Equals(oldSig, _listSnapshotSignature, StringComparison.Ordinal))
            anyChanged = true;

        var checkIds = new HashSet<Guid>(watchedProfileIds.Where(id => id != Guid.Empty));
        foreach (var p in refreshedList)
        {
            if (p.IsEnabled && p.UniqueId != Guid.Empty)
                checkIds.Add(p.UniqueId);
        }
        foreach (var g in _config.CustomizePlusGroupAssignments)
        {
            if (g.ProfileId is { } pid && pid != Guid.Empty)
                checkIds.Add(pid);
            if (g.StashedProfileId is { } spid && spid != Guid.Empty)
                checkIds.Add(spid);
        }

        foreach (var uid in checkIds)
        {
            if (RefreshProfileBoneMapSnapshot(uid, out _, out _))
                anyChanged = true;
        }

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
        {
            _reportedCache.Clear();
            ProfilesRevision++;
        }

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

    /// <summary>
    /// Reads a Customize+ profile's ordered saved templates directly (live Customize+ ProfileManager -> disk templates -> IPC JSON fallback)
    /// and merges enabled templates in order (later enabled template overwrites earlier per bone), matching Customize+ 1:1.
    /// </summary>
    public IReadOnlyDictionary<string, CustomizePlusBoneTransform>? GetSavedProfileBoneMap(Guid uniqueId, bool forceRefresh = false)
    {
        if (uniqueId == Guid.Empty)
            return null;

        var diskVer = Volatile.Read(ref _diskCacheVersion);
        if (diskVer != _profileBoneMapCacheDiskVer)
        {
            _profileBoneMapCache.Clear();
            _profileMetaCache.Clear();
            _profileBoneMapCacheDiskVer = diskVer;
        }

        if (!forceRefresh && _profileBoneMapCache.TryGetValue(uniqueId, out var cached))
            return cached;

        RefreshProfileBoneMapSnapshot(uniqueId, out var map, out _);
        return map;
    }

    private bool RefreshProfileBoneMapSnapshot(
        Guid uniqueId,
        out IReadOnlyDictionary<string, CustomizePlusBoneTransform>? map,
        out string? profileName)
    {
        map = null;
        profileName = null;

        if (uniqueId == Guid.Empty)
            return false;

        Dictionary<Guid, bool>? ipcTemplateStates = null;
        Dictionary<string, CustomizePlusBoneTransform>? ipcTemplateMap = null;
        if (_config.EnableCustomizePlusIntegration &&
            IsAvailable &&
            TryQueryGetTemplatesIpc(uniqueId, out var ipcStates, out var ipcBuiltMap))
        {
            ipcTemplateStates = ipcStates;
            ipcTemplateMap = ipcBuiltMap;
        }

        // 1. Live Customize+ ProfileManager in memory (exact ordered Profile.Templates & DisabledTemplates, live slider edits)
        if (_config.EnableCustomizePlusIntegration &&
            IsAvailable &&
            TryBuildBoneMapFromLiveProfileManager(uniqueId, ipcTemplateStates, out var liveMap, out var liveName))
        {
            map = liveMap;
            profileName = liveName;
        }
        else if (ipcTemplateMap is not null)
        {
            // 2. Live CustomizePlus.Profile.GetTemplates IPC (in-memory ordered templates even before async disk flush)
            map = ipcTemplateMap;
            profileName = _savedProfilesCache.FirstOrDefault(p => p.UniqueId == uniqueId)?.Name;
        }
        else
        {
            // 3. Direct disk v6/legacy profiles/*.json + templates/*.json
            EnsureDiskCachesLoaded();
            if (_diskBoneMapCache.TryGetValue(uniqueId, out var diskMap))
            {
                map = diskMap;
                if (_diskProfilesCache.TryGetValue(uniqueId, out var diskObj))
                    profileName = diskObj["Name"]?.ToString()?.Trim();
            }
            else if (_config.EnableCustomizePlusIntegration && IsAvailable)
            {
                // 4. IPC GetByUniqueId fallback (e.g. if disk profiles directory is missing/non-standard)
                try
                {
                    var (code, ipcJson) = _getProfileByUniqueId.InvokeFunc(uniqueId);
                    if (code == 0 && !string.IsNullOrWhiteSpace(ipcJson))
                    {
                        var ipcObj = JObject.Parse(ipcJson);
                        profileName = (GetProp(ipcObj, "Name") ?? GetProp(ipcObj, "ProfileName"))?.ToString()?.Trim();
                        if (GetProp(ipcObj, "Bones") is JObject ipcBones && ipcBones.Count > 0)
                        {
                            map = ParseBonesFromJObject(ipcBones);
                        }
                        else if (GetProp(ipcObj, "Templates") is JArray)
                        {
                            EnsureDiskCachesLoaded();
                            map = BuildBoneMapFromDiskProfileObject(ipcObj, _diskTemplatesCache, preferInlineBones: true);
                        }
                        else
                        {
                            map = ParseBonesFromJObject(GetProp(ipcObj, "Bones") as JObject);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Debug($"CustomizePlus GetByUniqueId fallback failed for {uniqueId}: {ex.Message}");
                }
            }
        }

        if (map is null)
            return false;

        _profileBoneMapCache[uniqueId] = map;
        var resolvedName = !string.IsNullOrWhiteSpace(profileName)
            ? profileName
            : (_profileMetaCache.TryGetValue(uniqueId, out var existingMeta) ? existingMeta.Name : uniqueId.ToString("N")[..8]);
        _profileMetaCache[uniqueId] = (resolvedName, map.Count);

        var hash = ComputeBoneMapHash(resolvedName, map);
        if (!_profileHashById.TryGetValue(uniqueId, out var prevHash) || !string.Equals(prevHash, hash, StringComparison.Ordinal))
        {
            _profileHashById[uniqueId] = hash;
            _profileRevisionById[uniqueId] = (_profileRevisionById.TryGetValue(uniqueId, out var cur) ? cur : 0L) + 1L;
            LiveProfilesChanged?.Invoke(uniqueId);
            return true;
        }

        return false;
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
            var map = GetSavedProfileBoneMap(uniqueId, forceRefresh);
            if (_profileMetaCache.TryGetValue(uniqueId, out var refreshed))
                return refreshed;
            if (map is not null)
                boneCount = map.Count;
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

    private long EnsureDiskCachesLoaded()
    {
        var targetVer = Volatile.Read(ref _diskCacheVersion);
        if (_loadedDiskCacheVersion == targetVer)
            return targetVer;

        _diskTemplatesCache.Clear();
        _diskProfilesCache.Clear();
        _diskBoneMapCache.Clear();
        _diskSavedProfilesCache.Clear();

        if (!string.IsNullOrWhiteSpace(_pluginConfigsDir))
        {
            LoadDiskTemplatesIntoCache();

            var profilesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "profiles");
            if (Directory.Exists(profilesDir))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(profilesDir, "*.json", SearchOption.AllDirectories))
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

                            var boneMap = BuildBoneMapFromDiskProfileObject(obj, _diskTemplatesCache);
                            _diskProfilesCache[uid] = obj;
                            _diskBoneMapCache[uid] = boneMap;

                            _diskSavedProfilesCache.Add(new CustomizePlusSavedProfileInfo(
                                uid,
                                name,
                                virtualPath,
                                priority,
                                isEnabled,
                                charTargets.Count,
                                boneMap.Count,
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

    private List<CustomizePlusSavedProfileInfo> LoadSavedProfilesFromDisk()
    {
        EnsureDiskCachesLoaded();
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
            var worldId = ReadUInt16Token(cObj["WorldId"] ?? cObj["HomeWorld"]);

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

            var dataId = ReadUInt32Token(cObj["DataId"]) is var d && d != 0
                ? d
                : ReadUInt32Token(cObj["CharacterSubType"] ?? cObj["Kind"]);

            targets.Add(new CustomizePlusCharacterTarget(cName, worldId, charType, dataId));
        }

        return targets;
    }

    private static ushort ReadUInt16Token(JToken? tok)
    {
        if (tok is null)
            return 0;
        try
        {
            var val = tok.Value<long>();
            return val is >= 0 and <= ushort.MaxValue ? (ushort)val : (ushort)0;
        }
        catch
        {
            return 0;
        }
    }

    private static uint ReadUInt32Token(JToken? tok)
    {
        if (tok is null)
            return 0;
        try
        {
            var val = tok.Value<long>();
            return val is >= 0 and <= uint.MaxValue ? (uint)val : 0u;
        }
        catch
        {
            return 0;
        }
    }

    private void LoadDiskTemplatesIntoCache()
    {
        var templatesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "templates");
        if (!Directory.Exists(templatesDir))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(templatesDir, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    var obj = JObject.Parse(File.ReadAllText(file));
                    if (Guid.TryParse(obj["UniqueId"]?.ToString(), out var tid) && tid != Guid.Empty)
                    {
                        _diskTemplatesCache[tid] = obj;
                    }
                    else if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var fileTid) && fileTid != Guid.Empty)
                    {
                        _diskTemplatesCache[fileTid] = obj;
                    }
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static Dictionary<string, CustomizePlusBoneTransform> BuildBoneMapFromDiskProfileObject(
        JObject profileObj,
        Dictionary<Guid, JObject> templatesById,
        bool preferInlineBones = false)
    {
        if (GetProp(profileObj, "Bones") is JObject directBones && directBones.Count > 0)
            return ParseBonesFromJObject(directBones);

        var merged = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);
        if (GetProp(profileObj, "Templates") is not JArray tplArr)
            return merged;

        var disabled = new HashSet<Guid>();
        if (GetProp(profileObj, "DisabledTemplates") is JArray disArr)
        {
            foreach (var d in disArr)
            {
                if (d is JObject dObj)
                {
                    var didTok = GetProp(dObj, "TemplateId") ?? GetProp(dObj, "UniqueId") ?? GetProp(dObj, "Id");
                    if (didTok is not null && Guid.TryParse(didTok.ToString(), out var didObj) && didObj != Guid.Empty)
                        disabled.Add(didObj);
                }
                else if (Guid.TryParse(d.ToString(), out var did) && did != Guid.Empty)
                {
                    disabled.Add(did);
                }
            }
        }

        foreach (var t in tplArr)
        {
            var tid = Guid.Empty;
            var tplEnabled = true;
            JObject? inlineBones = null;

            if (t is JObject tObj)
            {
                if (!IsJObjectEntryEnabled(tObj))
                    tplEnabled = false;

                var idTok = GetProp(tObj, "TemplateId") ?? GetProp(tObj, "UniqueId") ?? GetProp(tObj, "Id");
                if (idTok is not null)
                    Guid.TryParse(idTok.ToString(), out tid);

                if (tid == Guid.Empty && GetProp(tObj, "Template") is JObject nestedTpl)
                {
                    if (!IsJObjectEntryEnabled(nestedTpl))
                        tplEnabled = false;
                    var nestedIdTok = GetProp(nestedTpl, "UniqueId") ?? GetProp(nestedTpl, "TemplateId") ?? GetProp(nestedTpl, "Id");
                    if (nestedIdTok is not null)
                        Guid.TryParse(nestedIdTok.ToString(), out tid);
                    inlineBones = GetProp(nestedTpl, "Bones") as JObject;
                }

                inlineBones ??= GetProp(tObj, "Bones") as JObject;
                if (tid == Guid.Empty && inlineBones is null)
                    continue;
            }
            else if (!Guid.TryParse(t.ToString(), out tid))
            {
                continue;
            }

            if (!tplEnabled || (tid != Guid.Empty && disabled.Contains(tid)))
                continue;

            JObject? tplBones = null;
            if (preferInlineBones && inlineBones is not null)
            {
                tplBones = inlineBones;
            }
            else if (tid != Guid.Empty && templatesById.TryGetValue(tid, out var tplObj))
            {
                if (!IsJObjectEntryEnabled(tplObj))
                    continue;
                tplBones = GetProp(tplObj, "Bones") as JObject;
            }
            else
            {
                tplBones = inlineBones;
            }

            if (tplBones is null)
                continue;

            foreach (var prop in tplBones.Properties())
            {
                if (prop.Value is not JObject bv)
                    continue;

                merged[prop.Name] = ParseSingleBoneJObject(bv);
            }
        }

        RemoveUneditedBones(merged);
        return merged;
    }

    private static bool IsJObjectEntryEnabled(JObject obj)
    {
        var enabledTok = GetProp(obj, "Enabled") ?? GetProp(obj, "IsEnabled");
        if (enabledTok is { Type: JTokenType.Boolean } && !enabledTok.Value<bool>())
            return false;

        var disabledTok = GetProp(obj, "Disabled") ?? GetProp(obj, "IsDisabled");
        if (disabledTok is { Type: JTokenType.Boolean } && disabledTok.Value<bool>())
            return false;

        return true;
    }

    private static Dictionary<string, CustomizePlusBoneTransform> ParseBonesFromJObject(JObject? bonesObj)
    {
        var merged = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);
        if (bonesObj is null)
            return merged;

        foreach (var prop in bonesObj.Properties())
        {
            if (prop.Value is not JObject bv)
                continue;
            merged[prop.Name] = ParseSingleBoneJObject(bv);
        }

        RemoveUneditedBones(merged);
        return merged;
    }

    private static CustomizePlusBoneTransform ParseSingleBoneJObject(JObject bv)
    {
        var t = ReadVec3(GetProp(bv, "Translation"), Vector3.Zero);
        var r = ReadVec3(GetProp(bv, "Rotation"), Vector3.Zero);
        var s = ReadVec3(GetProp(bv, "Scaling"), Vector3.One);
        var cs = ReadVec3(GetProp(bv, "ChildScaling"), Vector3.One);

        var propTrans = GetProp(bv, "PropagateTranslation")?.Value<bool>() ?? false;
        var propRot = GetProp(bv, "PropagateRotation")?.Value<bool>() ?? false;
        var propScale = GetProp(bv, "PropagateScale")?.Value<bool>()
            ?? GetProp(bv, "PropagateScaling")?.Value<bool>()
            ?? false;
        var csIndep = GetProp(bv, "ChildScalingIndependent")?.Value<bool>()
            ?? GetProp(bv, "ChildScaleIndependent")?.Value<bool>()
            ?? false;

        if (s == Vector3.Zero)
            s = Vector3.One;
        if (cs == Vector3.Zero)
            cs = Vector3.One;

        return new CustomizePlusBoneTransform(t, r, s, cs, propTrans, propRot, propScale, csIndep);
    }

    private static void RemoveUneditedBones(Dictionary<string, CustomizePlusBoneTransform> map)
    {
        if (map.Count == 0)
            return;

        List<string>? toRemove = null;
        foreach (var kv in map)
        {
            if (!IsBoneTransformEdited(kv.Value))
            {
                toRemove ??= [];
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var k in toRemove)
                map.Remove(k);
        }
    }

    private static bool IsBoneTransformEdited(in CustomizePlusBoneTransform tr) =>
        tr.Translation != Vector3.Zero ||
        tr.RotationDeg != Vector3.Zero ||
        tr.Scaling != Vector3.One ||
        (tr.ChildScalingIndependent && tr.ChildScaling != Vector3.One);

    private static JToken? GetProp(JObject obj, string name) =>
        obj.GetValue(name, StringComparison.OrdinalIgnoreCase);

    private static Vector3 ReadVec3(JToken? tok, Vector3 fallback)
    {
        if (tok is not JObject obj)
            return fallback;
        return new Vector3(
            GetProp(obj, "X")?.Value<float>() ?? fallback.X,
            GetProp(obj, "Y")?.Value<float>() ?? fallback.Y,
            GetProp(obj, "Z")?.Value<float>() ?? fallback.Z);
    }

    private static string ComputeBoneMapHash(string name, IReadOnlyDictionary<string, CustomizePlusBoneTransform> map)
    {
        var sb = new StringBuilder(map.Count * 64);
        sb.Append(name).Append('|');
        foreach (var kv in map.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var b = kv.Value;
            sb.Append(kv.Key).Append(':')
              .Append(b.Translation.X.ToString("R")).Append(',').Append(b.Translation.Y.ToString("R")).Append(',').Append(b.Translation.Z.ToString("R")).Append('|')
              .Append(b.RotationDeg.X.ToString("R")).Append(',').Append(b.RotationDeg.Y.ToString("R")).Append(',').Append(b.RotationDeg.Z.ToString("R")).Append('|')
              .Append(b.Scaling.X.ToString("R")).Append(',').Append(b.Scaling.Y.ToString("R")).Append(',').Append(b.Scaling.Z.ToString("R")).Append('|')
              .Append(b.ChildScaling.X.ToString("R")).Append(',').Append(b.ChildScaling.Y.ToString("R")).Append(',').Append(b.ChildScaling.Z.ToString("R")).Append('|')
              .Append(b.PropagateTranslation ? '1' : '0')
              .Append(b.PropagateRotation ? '1' : '0')
              .Append(b.PropagateScale ? '1' : '0')
              .Append(b.ChildScalingIndependent ? '1' : '0')
              .Append(';');
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    public CustomizePlusOwnSettings GetOwnSettings(bool forceRefresh = false)
    {
        var now = Environment.TickCount64;
        if (!forceRefresh && !_ipcEventPending && !_diskChangedPending && now - _lastOwnConfigCheckTick < 1000)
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
        string? rawActorName = null,
        uint nameId = 0)
    {
        var matches = FindMatchingNativeCustomizePlusProfilesForActor(
            actor,
            worldId,
            baseId,
            rawActorName,
            nameId);
        if (matches.Count > 0)
        {
            var highest = matches[^1];
            matchedProfileName = highest.Name;
            matchedProfileId = highest.UniqueId;
            return true;
        }

        matchedProfileName = string.Empty;
        matchedProfileId = Guid.Empty;
        return false;
    }

    /// <summary>
    /// Returns all enabled native Customize+ profiles that match the actor, ordered from
    /// lowest priority (applied first) to highest priority (applied last).
    /// </summary>
    public IReadOnlyList<CustomizePlusSavedProfileInfo> FindMatchingNativeCustomizePlusProfilesForActor(
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        string? rawActorName = null,
        uint nameId = 0)
    {
        if (!IsActorAllowedByCustomizePlusSettings(actor))
            return Array.Empty<CustomizePlusSavedProfileInfo>();

        var settings = GetOwnSettings();
        var profiles = GetSavedProfiles();
        var seenIds = new HashSet<Guid>();
        var result = new List<CustomizePlusSavedProfileInfo>();

        // 1. Lowest priority: Customize+ DefaultProfile / DefaultLocalPlayerProfile
        if ((actor.IsPlayerCharacter || actor.ObjectKind == ObjectKind.Retainer) &&
            settings.DefaultProfileId != Guid.Empty)
        {
            var defProf = profiles.FirstOrDefault(p => p.UniqueId == settings.DefaultProfileId && p.IsEnabled);
            if (defProf is not null && seenIds.Add(defProf.UniqueId))
                result.Add(defProf);
        }

        if ((actor.IsLocalPlayer || actor.SpecialScreen == SpecialScreenKind.Lobby) &&
            settings.DefaultLocalPlayerProfileId != Guid.Empty)
        {
            var defLocal = profiles.FirstOrDefault(p => p.UniqueId == settings.DefaultLocalPlayerProfileId && p.IsEnabled);
            if (defLocal is not null && seenIds.Add(defLocal.UniqueId))
                result.Add(defLocal);
        }

        // _savedProfilesCache is sorted highest-priority-first (Priority desc, Name asc).
        // Iterate in reverse so lower-priority matches are applied first and higher-priority matches last.
        var wildcardMatches = new List<CustomizePlusSavedProfileInfo>();
        var explicitMatches = new List<CustomizePlusSavedProfileInfo>();

        for (var i = profiles.Count - 1; i >= 0; i--)
        {
            var prof = profiles[i];
            if (!prof.IsEnabled || prof.Characters is null || prof.Characters.Count == 0)
                continue;

            var matchesExplicit = false;
            var matchesWildcard = false;
            foreach (var target in prof.Characters)
            {
                if (IsCharacterTargetMatch(target, actor, worldId, baseId, nameId, rawActorName, allowWildcards: false))
                {
                    matchesExplicit = true;
                    break;
                }

                if (IsCharacterTargetMatch(target, actor, worldId, baseId, nameId, rawActorName, allowWildcards: true))
                    matchesWildcard = true;
            }

            if (matchesExplicit)
                explicitMatches.Add(prof);
            else if (matchesWildcard)
                wildcardMatches.Add(prof);
        }

        // 2. Wildcard character targets (lowest Priority -> highest Priority)
        foreach (var prof in wildcardMatches)
        {
            if (seenIds.Add(prof.UniqueId))
                result.Add(prof);
        }

        // 3. Explicit character targets (lowest Priority -> highest Priority)
        foreach (var prof in explicitMatches)
        {
            if (seenIds.Add(prof.UniqueId))
                result.Add(prof);
        }

        return result;
    }

    private static bool IsCharacterTargetMatch(
        CustomizePlusCharacterTarget target,
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        uint nameId,
        string? rawActorName,
        bool allowWildcards)
    {
        var cleanTargetName = target.Name?.Trim() ?? string.Empty;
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

        if (target.ObjectKind is not 0 and not 255)
        {
            var kindMatched = target.ObjectKind switch
            {
                1 => actor.IsPlayerCharacter,
                2 => actor.IsMinion || actor.IsMount || actor.IsFashionAccessory || actor.ObjectKind == ObjectKind.BattleNpc,
                3 => actor.SpecialScreen != SpecialScreenKind.None || (!actor.IsClientObject && actor.ObjectIndex >= 240),
                4 => actor.IsNpc || actor.ObjectKind is ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Cutscene,
                5 => actor.ObjectKind == ObjectKind.Retainer,
                _ => target.ObjectKind == (byte)actor.ObjectKind,
            };

            if (!kindMatched)
                return false;
        }

        if (target.DataId != 0 && target.DataId != ushort.MaxValue)
        {
            var actorKindByte = (uint)(byte)actor.ObjectKind;
            var subMatchesKind = target.DataId == actorKindByte ||
                                 (actor.ObjectKind == ObjectKind.Cutscene && target.DataId is (uint)ObjectKind.EventNpc or (uint)ObjectKind.BattleNpc);
            var subMatchesBaseId = (baseId != 0 && target.DataId == baseId) || (nameId != 0 && target.DataId == nameId);
            if (target.DataId <= 20)
            {
                if (!subMatchesKind && !subMatchesBaseId)
                    return false;
            }
            else if ((baseId != 0 || nameId != 0) && !subMatchesBaseId)
            {
                return false;
            }
        }

        if (target.WorldId != 0 && target.WorldId != ushort.MaxValue && worldId != 0 && target.WorldId != worldId)
            return false;

        if (isWildcard)
            return true;

        if (string.IsNullOrWhiteSpace(cleanTargetName))
            return target.DataId > 20 && ((baseId != 0 && target.DataId == baseId) || (nameId != 0 && target.DataId == nameId));

        return string.Equals(cleanTargetName, actor.Name, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(rawActorName) &&
                string.Equals(cleanTargetName, rawActorName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public void InvalidateProfilesCache()
    {
        _lastProfileListFetchTick = 0;
        _profileMetaCache.Clear();
        _profileBoneMapCache.Clear();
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
        _profileBoneMapCache.Clear();
        _profileHashById.Clear();
        _profileRevisionById.Clear();
        _diskTemplatesCache.Clear();
        _diskProfilesCache.Clear();
        _diskBoneMapCache.Clear();
        _diskSavedProfilesCache.Clear();
        _savedProfilesCache.Clear();
        ResetRuntimeReflectionCache();
    }

    public bool TryGetCutsceneParentIndex(ushort objIndex, out int parentIndex)
    {
        parentIndex = -1;
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable || objIndex < 200)
            return false;

        if (!TryEnsureRuntimeServicesResolved() || _cutsceneServiceObj is null || _csGetParentIdxMethod is null)
            return false;

        try
        {
            var raw = _csGetParentIdxMethod.Invoke(_cutsceneServiceObj, [objIndex]);
            if (raw is short s && s >= 0 && s != objIndex)
            {
                parentIndex = s;
                return true;
            }
            if (raw is int i && i >= 0 && i != objIndex)
            {
                parentIndex = i;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Customize+ CutsceneService inspection reset: {ex.Message}");
            ResetRuntimeReflectionCache();
        }

        return false;
    }

    public bool TryFindActiveArmatureProfileForActor(
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        uint nameId,
        string? rawActorName,
        Func<Guid, bool> isOwnedTempGuid,
        out string profileName,
        out Guid profileId,
        int cutsceneParentIdx = -1,
        uint parentBaseId = 0,
        uint parentNameId = 0)
    {
        profileName = string.Empty;
        profileId = Guid.Empty;
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable)
            return false;

        if (!TryEnsureRuntimeServicesResolved() || _armatureManagerObj is null)
            return false;

        try
        {
            var armDict = _amArmatures.GetValue(_armatureManagerObj) as IDictionary;
            if (armDict is null || armDict.Count == 0)
                return false;

            var editorProfileId = GetEditorProfileUniqueId();
            foreach (DictionaryEntry entry in armDict)
            {
                var armObj = entry.Value;
                if (armObj is null)
                    continue;

                if (ReadBoolMember(armObj, _armIsBuilt, true) == false)
                    continue;

                var profObj = _armProfile.GetValue(armObj);
                if (profObj is null)
                    continue;

                if (ReadBoolMember(profObj, _cpProfEnabled, true) == false)
                    continue;

                if (_cpProfType.IsValid)
                {
                    var pTypeVal = _cpProfType.GetValue(profObj);
                    if (pTypeVal is not null &&
                        (pTypeVal.ToString()?.Equals("Editor", StringComparison.OrdinalIgnoreCase) == true ||
                         (pTypeVal is IConvertible && Convert.ToInt32(pTypeVal) == 2)))
                    {
                        continue;
                    }
                }

                var pid = _cpProfUniqueId.GetValue(profObj) is Guid g ? g : Guid.Empty;
                if (pid == Guid.Empty || (editorProfileId != Guid.Empty && pid == editorProfileId) || isOwnedTempGuid(pid))
                    continue;

                var aidObj = _armActorId.GetValue(armObj) ?? entry.Key;
                if (!TryExtractEditorTarget(aidObj, out var target))
                    continue;

                if (!IsArmatureTargetMatch(target, actor, worldId, baseId, nameId, cutsceneParentIdx, parentBaseId, parentNameId, rawActorName))
                    continue;

                var pName = _cpProfName.GetValue(profObj)?.ToString()?.Trim();
                profileName = string.IsNullOrWhiteSpace(pName) ? pid.ToString("N")[..8] : pName;
                profileId = pid;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Customize+ ArmatureManager inspection reset: {ex.Message}");
            ResetRuntimeReflectionCache();
        }

        return false;
    }

    private static bool IsArmatureTargetMatch(
        CustomizePlusEditorTarget t,
        LiveActorClassification actor,
        ushort worldId,
        uint baseId,
        uint nameId,
        int cutsceneParentIdx,
        uint parentBaseId,
        uint parentNameId,
        string? rawActorName)
    {
        var cleanActorName = !string.IsNullOrWhiteSpace(rawActorName) ? rawActorName.Trim() : actor.Name;
        var isUiSlot = actor.IsClientObject || actor.SpecialScreen != SpecialScreenKind.None || actor.ObjectIndex >= 240;
        switch (t.IdentifierType)
        {
            case 1: // Player
            {
                if (!actor.IsPlayerCharacter)
                    return false;
                if (t.IndexOrWorld != 0 && t.IndexOrWorld != ushort.MaxValue && worldId != 0 && t.IndexOrWorld != worldId)
                    return false;
                var cleanTarget = t.Name;
                var atIdx = cleanTarget.IndexOf('@');
                if (atIdx > 0)
                    cleanTarget = cleanTarget[..atIdx].Trim();
                return !string.IsNullOrWhiteSpace(cleanTarget) &&
                       (string.Equals(cleanTarget, cleanActorName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cleanTarget, actor.Name, StringComparison.OrdinalIgnoreCase));
            }
            case 2: // Owned
            {
                if (isUiSlot)
                    return false;
                if (!(actor.IsMinion || actor.IsMount || actor.IsFashionAccessory || actor.ObjectKind == ObjectKind.BattleNpc))
                    return false;
                if (t.ObjectKind != 0 && t.ObjectKind != (byte)actor.ObjectKind && actor.ObjectKind != ObjectKind.Cutscene)
                    return false;
                return t.DataId == 0 ||
                       t.DataId == baseId ||
                       (nameId != 0 && t.DataId == nameId) ||
                       (baseId == 952 && t.DataId == 780) ||
                       (parentBaseId != 0 && t.DataId == parentBaseId) ||
                       (parentNameId != 0 && t.DataId == parentNameId);
            }
            case 3: // Special (ScreenActor)
                return actor.ObjectIndex == t.IndexOrWorld;
            case 4: // Npc
            {
                if (isUiSlot)
                    return false;
                if (!(actor.IsNpc || actor.ObjectKind is ObjectKind.EventNpc or ObjectKind.BattleNpc or ObjectKind.Cutscene))
                    return false;
                if (t.IndexOrWorld != ushort.MaxValue &&
                    actor.ObjectIndex != t.IndexOrWorld &&
                    cutsceneParentIdx != t.IndexOrWorld)
                {
                    return false;
                }
                if (t.DataId != 0 &&
                    (t.DataId == baseId ||
                     (nameId != 0 && t.DataId == nameId) ||
                     (baseId == 952 && t.DataId == 780) ||
                     (parentBaseId != 0 && t.DataId == parentBaseId) ||
                     (parentNameId != 0 && t.DataId == parentNameId) ||
                     (parentBaseId == 952 && t.DataId == 780)))
                {
                    return true;
                }
                return !string.IsNullOrWhiteSpace(t.Name) &&
                       (string.Equals(t.Name, cleanActorName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t.Name, actor.Name, StringComparison.OrdinalIgnoreCase));
            }
            case 5: // Retainer
                return actor.ObjectKind == ObjectKind.Retainer &&
                       !string.IsNullOrWhiteSpace(t.Name) &&
                       (string.Equals(t.Name, cleanActorName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t.Name, actor.Name, StringComparison.OrdinalIgnoreCase));
            default:
                return false;
        }
    }

    public Guid GetEditorProfileUniqueId()
    {
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable)
            return Guid.Empty;

        if (!TryEnsureRuntimeServicesResolved() || _editorManagerObj is null || !_edProfile.IsValid || !_edProfUniqueId.IsValid)
            return Guid.Empty;

        try
        {
            var editorProfile = _edProfile.GetValue(_editorManagerObj);
            if (editorProfile is not null && _edProfUniqueId.GetValue(editorProfile) is Guid uid)
                return uid;
        }
        catch
        {
            // Ignore reflection error on transient reload
        }

        return Guid.Empty;
    }

    private bool TryQueryGetTemplatesIpc(
        Guid uniqueId,
        out Dictionary<Guid, bool> templateEnabledStates,
        out Dictionary<string, CustomizePlusBoneTransform> result)
    {
        templateEnabledStates = null!;
        result = null!;
        if (uniqueId == Guid.Empty || _getProfileTemplatesUnavailable)
            return false;

        try
        {
            var (code, templates) = _getProfileTemplates.InvokeFunc(uniqueId);
            if (code != 0 || templates is null)
                return false;

            var states = new Dictionary<Guid, bool>(templates.Count);
            var merged = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < templates.Count; i++)
            {
                var tpl = templates[i];
                if (tpl.UniqueId != Guid.Empty)
                    states[tpl.UniqueId] = tpl.IsEnabled;

                if (!tpl.IsEnabled || tpl.Bones is null)
                    continue;

                for (var b = 0; b < tpl.Bones.Count; b++)
                {
                    var bone = tpl.Bones[b];
                    if (string.IsNullOrWhiteSpace(bone.Name))
                        continue;

                    var scale = bone.Scale == Vector3.Zero ? Vector3.One : bone.Scale;
                    var childScale = bone.ChildScale == Vector3.Zero ? Vector3.One : bone.ChildScale;
                    merged[bone.Name] = new CustomizePlusBoneTransform(
                        bone.Translation,
                        bone.Rotation,
                        scale,
                        childScale,
                        bone.PropagateTranslation,
                        bone.PropagateRotation,
                        bone.PropagateScale,
                        bone.ChildScaleIndependent);
                }
            }

            RemoveUneditedBones(merged);
            templateEnabledStates = states;
            result = merged;
            return true;
        }
        catch (Exception ex)
        {
            _getProfileTemplatesUnavailable = true;
            _log.Debug($"CustomizePlus Profile.GetTemplates IPC unavailable: {ex.Message}");
            return false;
        }
    }

    public bool TryGetActiveTemplateEditorTargets(out IReadOnlyList<CustomizePlusEditorTarget> targets)
    {
        targets = Array.Empty<CustomizePlusEditorTarget>();
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable)
            return false;

        if (!TryEnsureRuntimeServicesResolved() || _editorManagerObj is null)
            return false;

        try
        {
            if (ReadBoolMember(_editorManagerObj, _edIsActive) != true)
                return false;

            if (ReadBoolMember(_editorManagerObj, _edIsPaused) == true)
                return false;

            var editorProfile = _edProfile.GetValue(_editorManagerObj);
            if (editorProfile is not null && ReadBoolMember(editorProfile, _edProfEnabled, true) == false)
                return false;

            var list = new List<CustomizePlusEditorTarget>(1);
            if (editorProfile is not null && _edProfChars.GetValue(editorProfile) is IEnumerable chars)
            {
                foreach (var ch in chars)
                {
                    if (TryExtractEditorTarget(ch, out var parsed))
                        list.Add(parsed);
                }
            }

            if (_edCharacter.IsValid)
            {
                var ch = _edCharacter.GetValue(_editorManagerObj);
                if (TryExtractEditorTarget(ch, out var parsed) && !list.Contains(parsed))
                    list.Add(parsed);
            }

            if (list.Count == 0)
                return false;

            targets = list;
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug($"Customize+ TemplateEditorManager inspection reset: {ex.Message}");
            ResetRuntimeReflectionCache();
            return false;
        }
    }

    private bool TryBuildBoneMapFromLiveProfileManager(
        Guid uniqueId,
        IReadOnlyDictionary<Guid, bool>? ipcTemplateStates,
        out Dictionary<string, CustomizePlusBoneTransform> result,
        out string? profileName)
    {
        result = null!;
        profileName = null;

        if (!TryEnsureRuntimeServicesResolved() || _profileManagerObj is null)
            return false;

        try
        {
            if (_pmProfiles.GetValue(_profileManagerObj) is not IEnumerable profilesObj)
                return false;

            foreach (var profObj in profilesObj)
            {
                if (profObj is null)
                    continue;

                var pid = _cpProfUniqueId.GetValue(profObj) is Guid g ? g : Guid.Empty;
                if (pid != uniqueId)
                    continue;

                profileName = _cpProfName.GetValue(profObj)?.ToString()?.Trim();
                var merged = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);

                var disabled = new HashSet<Guid>();
                var disVal = _cpProfDisabledTemplates.GetValue(profObj);
                if (disVal is IDictionary disDict)
                {
                    foreach (DictionaryEntry de in disDict)
                    {
                        var isDis = de.Value is bool b ? b : true;
                        if (isDis)
                        {
                            var did = ExtractTemplateGuid(de.Key);
                            if (did != Guid.Empty)
                                disabled.Add(did);
                        }
                    }
                }
                else if (disVal is IEnumerable disEnum)
                {
                    foreach (var d in disEnum)
                    {
                        var did = ExtractTemplateGuid(d);
                        if (did != Guid.Empty)
                            disabled.Add(did);
                    }
                }

                var hasEnabledWhitelist = false;
                var enabledWhitelist = new HashSet<Guid>();
                if (_cpProfEnabledTemplates.IsValid && _cpProfEnabledTemplates.GetValue(profObj) is IEnumerable enEnum)
                {
                    hasEnabledWhitelist = true;
                    foreach (var e in enEnum)
                    {
                        var eid = ExtractTemplateGuid(e);
                        if (eid != Guid.Empty)
                            enabledWhitelist.Add(eid);
                    }
                }

                if (_cpProfTemplates.GetValue(profObj) is IEnumerable tplEnum)
                {
                    foreach (var rawEntry in tplEnum)
                    {
                        if (rawEntry is null)
                            continue;

                        // 1. Check wrapper-level enabled/disabled flags first.
                        if (_cpWrapEnabled.IsValid && ReadBoolMember(rawEntry, _cpWrapEnabled, true) == false)
                            continue;
                        if (_cpWrapDisabled.IsValid && ReadBoolMember(rawEntry, _cpWrapDisabled, false) == true)
                            continue;
                        if (!CheckDynamicEnabledFlags(rawEntry))
                            continue;

                        // 2. Unwrap underlying Template object (statically resolved or dynamic fallback).
                        var tplObj = rawEntry;
                        var wrapperTid = _cpWrapTemplateId.IsValid ? ExtractTemplateGuid(_cpWrapTemplateId.GetValue(rawEntry)) : Guid.Empty;
                        if (_cpWrapTemplate.IsValid)
                        {
                            var unwrapped = _cpWrapTemplate.GetValue(rawEntry);
                            if (unwrapped is not null)
                                tplObj = unwrapped;
                        }
                        else if (!_cpTplBones.IsValid || _cpTplBones.GetValue(rawEntry) is null)
                        {
                            var entryType = rawEntry.GetType();
                            var dynWrapTpl = ResolveMember(
                                entryType,
                                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                                "Template", "TemplateObject", "Value", "Item1");
                            if (dynWrapTpl.IsValid && dynWrapTpl.GetValue(rawEntry) is { } dynUnwrapped)
                                tplObj = dynUnwrapped;
                        }

                        var tid = ExtractTemplateGuid(tplObj);
                        if (tid == Guid.Empty)
                            tid = wrapperTid != Guid.Empty ? wrapperTid : ExtractTemplateGuid(rawEntry);

                        // 3. Enforce profile-level disabled/enabled checks across all representations.
                        if (tid != Guid.Empty && disabled.Contains(tid))
                            continue;
                        if (hasEnabledWhitelist && tid != Guid.Empty && !enabledWhitelist.Contains(tid))
                            continue;
                        if (ipcTemplateStates is not null &&
                            tid != Guid.Empty &&
                            ipcTemplateStates.TryGetValue(tid, out var ipcTplEnabled) &&
                            !ipcTplEnabled)
                        {
                            continue;
                        }

                        if (!IsTemplateEnabledOnProfileViaMethod(profObj, tplObj, tid))
                            continue;

                        if (!ReferenceEquals(tplObj, rawEntry))
                        {
                            if (_cpTplEnabled.IsValid && ReadBoolMember(tplObj, _cpTplEnabled, true) == false)
                                continue;
                            if (_cpTplDisabled.IsValid && ReadBoolMember(tplObj, _cpTplDisabled, false) == true)
                                continue;
                            if (!CheckDynamicEnabledFlags(tplObj))
                                continue;
                        }

                        // Resolve bones dictionary (falling back to TemplateManager by GUID if wrapper only stored ID)
                        var bonesDict = _cpTplBones.GetValue(tplObj) as IDictionary;
                        if (bonesDict is null && tid != Guid.Empty)
                        {
                            var fromMgr = FindLiveTemplateObjectById(tid);
                            if (fromMgr is not null)
                            {
                                if (!IsTemplateEnabledOnProfileViaMethod(profObj, fromMgr, tid) ||
                                    !CheckDynamicEnabledFlags(fromMgr))
                                {
                                    continue;
                                }
                                tplObj = fromMgr;
                                bonesDict = (_cpTplBones.GetValue(tplObj) ?? ResolveMember(
                                    tplObj.GetType(),
                                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                                    "Bones").GetValue(tplObj)) as IDictionary;
                            }
                        }

                        if (bonesDict is null)
                            continue;

                        foreach (DictionaryEntry boneEntry in bonesDict)
                        {
                            var bName = boneEntry.Key?.ToString();
                            var bt = boneEntry.Value;
                            if (string.IsNullOrEmpty(bName) || bt is null)
                                continue;

                            var trans = ReadVector3Member(bt, _cpBtTrans, Vector3.Zero);
                            var rot = ReadVector3Member(bt, _cpBtRot, Vector3.Zero);
                            var scale = ReadVector3Member(bt, _cpBtScale, Vector3.One);
                            var childScale = ReadVector3Member(bt, _cpBtChildScale, Vector3.One);
                            var propTrans = ReadBoolMember(bt, _cpBtPropTrans);
                            var propRot = ReadBoolMember(bt, _cpBtPropRot);
                            var propScale = ReadBoolMember(bt, _cpBtPropScale);
                            var childIndep = ReadBoolMember(bt, _cpBtChildIndep);

                            if (scale == Vector3.Zero)
                                scale = Vector3.One;
                            if (childScale == Vector3.Zero)
                                childScale = Vector3.One;

                            merged[bName] = new CustomizePlusBoneTransform(
                                trans,
                                rot,
                                scale,
                                childScale,
                                propTrans,
                                propRot,
                                propScale,
                                childIndep);
                        }
                    }
                }

                RemoveUneditedBones(merged);
                result = merged;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Customize+ ProfileManager inspection reset: {ex.Message}");
            ResetRuntimeReflectionCache();
        }

        return false;
    }

    private bool IsTemplateEnabledOnProfileViaMethod(object profObj, object tplObj, Guid tid)
    {
        if (_cpProfIsTemplateEnabledMethod is not null)
        {
            var pType = _cpProfIsTemplateEnabledMethod.GetParameters()[0].ParameterType;
            object? arg = null;
            if (pType == typeof(Guid))
                arg = tid != Guid.Empty ? tid : null;
            else if (pType.IsInstanceOfType(tplObj))
                arg = tplObj;

            if (arg is not null && _cpProfIsTemplateEnabledMethod.Invoke(profObj, [arg]) is bool en && !en)
                return false;
        }

        if (_cpProfIsTemplateDisabledMethod is not null)
        {
            var pType = _cpProfIsTemplateDisabledMethod.GetParameters()[0].ParameterType;
            object? arg = null;
            if (pType == typeof(Guid))
                arg = tid != Guid.Empty ? tid : null;
            else if (pType.IsInstanceOfType(tplObj))
                arg = tplObj;

            if (arg is not null && _cpProfIsTemplateDisabledMethod.Invoke(profObj, [arg]) is bool dis && dis)
                return false;
        }

        return true;
    }

    private object? FindLiveTemplateObjectById(Guid tid)
    {
        if (_templateManagerObj is null || !_tmTemplates.IsValid || tid == Guid.Empty)
            return null;

        if (_tmTemplates.GetValue(_templateManagerObj) is not IEnumerable list)
            return null;

        foreach (var item in list)
        {
            if (item is not null && ExtractTemplateGuid(item) == tid)
                return item;
        }

        return null;
    }

    private Guid ExtractTemplateGuid(object? item)
    {
        if (item is null)
            return Guid.Empty;
        if (item is Guid g)
            return g;
        if (item is string s)
            return Guid.TryParse(s, out var parsed) ? parsed : Guid.Empty;

        if (_cpTplUniqueId.IsValid && _cpTplUniqueId.Property?.DeclaringType?.IsInstanceOfType(item) == true &&
            _cpTplUniqueId.GetValue(item) is Guid tg && tg != Guid.Empty)
        {
            return tg;
        }

        const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var t = item.GetType();
        var acc = ResolveMember(t, AnyInst, "UniqueId", "TemplateId", "Id");
        var raw = acc.GetValue(item);
        if (raw is Guid rg)
            return rg;
        if (raw is string rs && Guid.TryParse(rs, out var rp))
            return rp;

        return Guid.Empty;
    }

    private static bool CheckDynamicEnabledFlags(object obj)
    {
        const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var t = obj.GetType();

        var enAcc = ResolveMember(t, AnyInst, "Enabled", "IsEnabled", "Active", "IsActive");
        if (enAcc.IsValid && enAcc.GetValue(obj) is bool enVal && !enVal)
            return false;

        if (t.Name.StartsWith("ValueTuple`", StringComparison.Ordinal))
        {
            var item2 = ResolveMember(t, AnyInst, "Item2");
            if (item2.IsValid && item2.GetValue(obj) is bool tupleEn && !tupleEn)
                return false;
        }

        var disAcc = ResolveMember(t, AnyInst, "Disabled", "IsDisabled");
        if (disAcc.IsValid && disAcc.GetValue(obj) is bool disVal && disVal)
            return false;

        return true;
    }

    private static Type? GetEnumerableElementType(Type? seqType)
    {
        if (seqType is null)
            return null;
        if (seqType.IsArray)
            return seqType.GetElementType();
        if (seqType.IsGenericType && seqType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return seqType.GetGenericArguments()[0];

        foreach (var iface in seqType.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                return iface.GetGenericArguments()[0];
        }

        if (seqType.IsGenericType && seqType.GetGenericArguments().Length == 1)
            return seqType.GetGenericArguments()[0];

        return null;
    }

    private bool TryEnsureRuntimeServicesResolved()
    {
        if (_editorManagerObj is not null &&
            _cplusAlcRef is not null &&
            _cplusAlcRef.TryGetTarget(out _))
        {
            return true;
        }

        ResetRuntimeReflectionCache();

        var now = Environment.TickCount64;
        if (now - _lastServiceResolveAttemptTick < 2000)
            return false;
        _lastServiceResolveAttemptTick = now;

        try
        {
            const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            foreach (var alc in AssemblyLoadContext.All)
            {
                Assembly? cplusAsm = null;
                Assembly? gameDataAsm = null;
                Type? editorMgrType = null;

                foreach (var asm in alc.Assemblies)
                {
                    var asmName = asm.GetName().Name;
                    if (string.IsNullOrWhiteSpace(asmName) ||
                        asmName.StartsWith("BoneForge", StringComparison.OrdinalIgnoreCase) ||
                        asmName.Contains("Tests", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (asmName.Equals("CustomizePlus.GameData", StringComparison.OrdinalIgnoreCase))
                    {
                        gameDataAsm = asm;
                        continue;
                    }

                    if (!asmName.Contains("CustomizePlus", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var candidateType = asm.GetType("CustomizePlus.Templates.TemplateEditorManager", throwOnError: false);
                    if (candidateType is not null)
                    {
                        cplusAsm = asm;
                        editorMgrType = candidateType;
                    }
                }

                if (cplusAsm is null || editorMgrType is null)
                    continue;

                if (!TryFindServiceResolver(alc, cplusAsm, editorMgrType, out var editorObj, out var resolverContainer))
                    continue;

                var isActiveAcc = ResolveMember(editorMgrType, AnyInst, "IsEditorActive");
                if (!isActiveAcc.IsValid)
                    continue;

                var isPausedAcc = ResolveMember(editorMgrType, AnyInst, "IsEditorPaused");
                var profileAcc = ResolveMember(editorMgrType, AnyInst, "EditorProfile");
                var charAcc = ResolveMember(editorMgrType, AnyInst, "Character");

                var profileType = GetMemberType(profileAcc);
                MemberAccessor profUniqueIdAcc = default;
                MemberAccessor profEnabledAcc = default;
                MemberAccessor profCharsAcc = default;
                if (profileType is not null)
                {
                    profUniqueIdAcc = ResolveMember(profileType, AnyInst, "UniqueId");
                    profEnabledAcc = ResolveMember(profileType, AnyInst, "Enabled", "IsEnabled");
                    profCharsAcc = ResolveMember(profileType, AnyInst, "Characters");
                }

                var aidType = GetMemberType(charAcc)
                    ?? GetMemberType(profCharsAcc)?.GetGenericArguments().FirstOrDefault();
                if (aidType is null)
                    continue;

                CacheActorIdentifierAccessors(aidType);

                // Resolve ProfileManager & TemplateManager
                var templateMgrType = cplusAsm.GetType("CustomizePlus.Templates.TemplateManager", throwOnError: false);
                var templateMgrObj = templateMgrType is not null && resolverContainer is not null
                    ? TryResolveFromContainer(resolverContainer, templateMgrType)
                    : null;
                if (templateMgrObj is not null && templateMgrType is not null)
                    _tmTemplates = ResolveMember(templateMgrType, AnyInst, "Templates", "_templates");

                var profileMgrType = cplusAsm.GetType("CustomizePlus.Profiles.ProfileManager", throwOnError: false);
                var profileMgrObj = profileMgrType is not null && resolverContainer is not null
                    ? TryResolveFromContainer(resolverContainer, profileMgrType)
                    : null;
                if (profileMgrObj is not null && profileMgrType is not null)
                {
                    _pmProfiles = ResolveMember(profileMgrType, AnyInst, "Profiles", "_profiles");

                    var profType = cplusAsm.GetType("CustomizePlus.Profiles.Data.Profile", throwOnError: false)
                        ?? profileType;
                    if (profType is not null)
                    {
                        _cpProfUniqueId = ResolveMember(profType, AnyInst, "UniqueId");
                        _cpProfName = ResolveMember(profType, AnyInst, "Name");
                        _cpProfEnabled = ResolveMember(profType, AnyInst, "Enabled", "IsEnabled");
                        _cpProfType = ResolveMember(profType, AnyInst, "ProfileType");
                        _cpProfTemplates = ResolveMember(profType, AnyInst, "Templates", "_templates");
                        _cpProfDisabledTemplates = ResolveMember(
                            profType,
                            AnyInst,
                            "DisabledTemplates",
                            "_disabledTemplates",
                            "DisabledTemplateIds",
                            "DisabledTemplateGuids");
                        _cpProfEnabledTemplates = ResolveMember(
                            profType,
                            AnyInst,
                            "EnabledTemplates",
                            "_enabledTemplates");
                        _cpProfIsTemplateEnabledMethod = profType
                            .GetMethods(AnyInst)
                            .FirstOrDefault(m => m.Name.Equals("IsTemplateEnabled", StringComparison.Ordinal) && m.GetParameters().Length == 1);
                        _cpProfIsTemplateDisabledMethod = profType
                            .GetMethods(AnyInst)
                            .FirstOrDefault(m => m.Name.Equals("IsTemplateDisabled", StringComparison.Ordinal) && m.GetParameters().Length == 1);
                    }

                    var tplType = cplusAsm.GetType("CustomizePlus.Templates.Data.Template", throwOnError: false);
                    var wrapType = GetEnumerableElementType(GetMemberType(_cpProfTemplates));
                    if (wrapType is not null && (tplType is null || (wrapType != tplType && !tplType.IsAssignableFrom(wrapType))))
                    {
                        _cpWrapTemplate = ResolveMember(wrapType, AnyInst, "Template", "TemplateObject", "Value", "Item1");
                        _cpWrapTemplateId = ResolveMember(wrapType, AnyInst, "TemplateId", "UniqueId", "Id");
                        _cpWrapEnabled = ResolveMember(wrapType, AnyInst, "Enabled", "IsEnabled", "Active", "IsActive");
                        if (!_cpWrapEnabled.IsValid && wrapType.Name.StartsWith("ValueTuple`", StringComparison.Ordinal))
                        {
                            var item2 = ResolveMember(wrapType, AnyInst, "Item2");
                            if (GetMemberType(item2) == typeof(bool))
                                _cpWrapEnabled = item2;
                        }
                        _cpWrapDisabled = ResolveMember(wrapType, AnyInst, "Disabled", "IsDisabled");
                    }

                    var effectiveTplType = tplType
                        ?? (GetMemberType(_cpWrapTemplate) is { } unwrappedTplType ? unwrappedTplType : wrapType);
                    if (effectiveTplType is not null)
                    {
                        _cpTplUniqueId = ResolveMember(effectiveTplType, AnyInst, "UniqueId", "TemplateId", "Id");
                        _cpTplBones = ResolveMember(effectiveTplType, AnyInst, "Bones");
                        _cpTplEnabled = ResolveMember(effectiveTplType, AnyInst, "Enabled", "IsEnabled");
                        _cpTplDisabled = ResolveMember(effectiveTplType, AnyInst, "Disabled", "IsDisabled");
                    }

                    var btType = cplusAsm.GetType("CustomizePlus.Core.Data.BoneTransform", throwOnError: false);
                    if (btType is not null)
                    {
                        _cpBtTrans = ResolveMember(btType, AnyInst, "Translation");
                        _cpBtRot = ResolveMember(btType, AnyInst, "Rotation");
                        _cpBtScale = ResolveMember(btType, AnyInst, "Scaling");
                        _cpBtChildScale = ResolveMember(btType, AnyInst, "ChildScaling");
                        _cpBtPropTrans = ResolveMember(btType, AnyInst, "PropagateTranslation");
                        _cpBtPropRot = ResolveMember(btType, AnyInst, "PropagateRotation");
                        _cpBtPropScale = ResolveMember(btType, AnyInst, "PropagateScale", "PropagateScaling");
                        _cpBtChildIndep = ResolveMember(btType, AnyInst, "ChildScalingIndependent", "ChildScaleIndependent");
                    }
                }

                // Resolve CutsceneService
                var csType = gameDataAsm?.GetType("CustomizePlus.GameData.Services.CutsceneService", throwOnError: false)
                    ?? alc.Assemblies
                        .Select(a => a.GetType("CustomizePlus.GameData.Services.CutsceneService", throwOnError: false))
                        .FirstOrDefault(t => t is not null);
                var csObj = csType is not null && resolverContainer is not null
                    ? TryResolveFromContainer(resolverContainer, csType)
                    : null;
                if (csObj is not null && csType is not null)
                {
                    _csGetParentIdxMethod = csType.GetMethod("GetParentIndex", AnyInst, null, [typeof(ushort)], null)
                        ?? csType.GetMethod("GetParentIndex", AnyInst, null, [typeof(int)], null);
                }

                // Resolve ArmatureManager
                var armMgrType = cplusAsm.GetType("CustomizePlus.Armatures.Services.ArmatureManager", throwOnError: false);
                var armMgrObj = armMgrType is not null && resolverContainer is not null
                    ? TryResolveFromContainer(resolverContainer, armMgrType)
                    : null;
                if (armMgrObj is not null && armMgrType is not null)
                {
                    _amArmatures = ResolveMember(armMgrType, AnyInst, "Armatures");

                    var armType = cplusAsm.GetType("CustomizePlus.Armatures.Data.Armature", throwOnError: false);
                    if (armType is not null)
                    {
                        _armProfile = ResolveMember(armType, AnyInst, "Profile");
                        _armActorId = ResolveMember(armType, AnyInst, "ActorIdentifier");
                        _armIsBuilt = ResolveMember(armType, AnyInst, "IsBuilt");
                        _armIsVisible = ResolveMember(armType, AnyInst, "IsVisible");
                        _armIsPendingRebind = ResolveMember(armType, AnyInst, "IsPendingProfileRebind");
                    }
                }

                _cplusAlcRef = new WeakReference<AssemblyLoadContext>(alc);
                _editorManagerObj = editorObj;
                _edIsActive = isActiveAcc;
                _edIsPaused = isPausedAcc;
                _edProfile = profileAcc;
                _edCharacter = charAcc;
                _edProfUniqueId = profUniqueIdAcc;
                _edProfEnabled = profEnabledAcc;
                _edProfChars = profCharsAcc;
                _profileManagerObj = profileMgrObj;
                _templateManagerObj = templateMgrObj;
                _cutsceneServiceObj = csObj;
                _armatureManagerObj = armMgrObj;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Failed resolving Customize+ runtime services: {ex.Message}");
            ResetRuntimeReflectionCache();
        }

        return false;
    }

    private static bool TryFindServiceResolver(
        AssemblyLoadContext alc,
        Assembly cplusAsm,
        Type targetServiceType,
        out object? serviceObj,
        out object? resolverContainer)
    {
        const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        serviceObj = null;
        resolverContainer = null;

        object? pluginInstance = null;
        foreach (var asm in alc.Assemblies)
        {
            var ecomLite = asm.GetType("ECommonsLite.ECommonsLiteMain", throwOnError: false)
                ?? asm.GetType("ECommons.ECommonsMain", throwOnError: false);
            if (ecomLite is null)
                continue;

            pluginInstance = ecomLite.GetField("Instance", AnyStatic)?.GetValue(null)
                ?? ecomLite.GetProperty("Instance", AnyStatic)?.GetValue(null);
            if (pluginInstance is null)
            {
                foreach (var sf in ecomLite.GetFields(AnyStatic))
                {
                    if (typeof(IDalamudPlugin).IsAssignableFrom(sf.FieldType))
                    {
                        pluginInstance = sf.GetValue(null);
                        if (pluginInstance is not null)
                            break;
                    }
                }
            }
            if (pluginInstance is not null)
                break;
        }

        if (pluginInstance is null)
        {
            foreach (var t in cplusAsm.GetTypes())
            {
                if (!typeof(IDalamudPlugin).IsAssignableFrom(t))
                    continue;

                pluginInstance = t.GetField("Instance", AnyStatic)?.GetValue(null)
                    ?? t.GetProperty("Instance", AnyStatic)?.GetValue(null);
                if (pluginInstance is not null)
                    break;
            }
        }

        if (pluginInstance is not null)
        {
            foreach (var f in pluginInstance.GetType().GetFields(AnyInst))
            {
                var val = f.GetValue(pluginInstance);
                if (val is null)
                    continue;

                var svc = TryResolveFromContainer(val, targetServiceType);
                if (svc is not null)
                {
                    serviceObj = svc;
                    resolverContainer = val;
                    return true;
                }
            }

            foreach (var p in pluginInstance.GetType().GetProperties(AnyInst))
            {
                if (p.GetIndexParameters().Length != 0)
                    continue;

                var val = p.GetValue(pluginInstance);
                if (val is null)
                    continue;

                var svc = TryResolveFromContainer(val, targetServiceType);
                if (svc is not null)
                {
                    serviceObj = svc;
                    resolverContainer = val;
                    return true;
                }
            }
        }

        return false;
    }

    private static object? TryResolveFromContainer(object container, Type serviceType)
    {
        if (container is IServiceProvider sp)
        {
            try
            {
                var resolved = sp.GetService(serviceType);
                if (resolved is not null && serviceType.IsInstanceOfType(resolved))
                    return resolved;
            }
            catch { /* ignore */ }
        }

        var cType = container.GetType();
        var getSvcNonGeneric = cType.GetMethod(
            "GetService",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(Type)],
            modifiers: null);
        if (getSvcNonGeneric is not null)
        {
            try
            {
                var resolved = getSvcNonGeneric.Invoke(container, [serviceType]);
                if (resolved is not null && serviceType.IsInstanceOfType(resolved))
                    return resolved;
            }
            catch { /* ignore */ }
        }

        var getSvcGeneric = cType
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "GetService" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        if (getSvcGeneric is not null)
        {
            try
            {
                var resolved = getSvcGeneric.MakeGenericMethod(serviceType).Invoke(container, null);
                if (resolved is not null && serviceType.IsInstanceOfType(resolved))
                    return resolved;
            }
            catch { /* ignore */ }
        }

        return null;
    }

    private void CacheActorIdentifierAccessors(Type aidType)
    {
        const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        _aidTypeField = aidType.GetField("Type", AnyInst);
        _aidTypeProp = aidType.GetProperty("Type", AnyInst);
        _aidKindField = aidType.GetField("Kind", AnyInst);
        _aidKindProp = aidType.GetProperty("Kind", AnyInst);
        _aidHomeWorldField = aidType.GetField("HomeWorld", AnyInst);
        _aidHomeWorldProp = aidType.GetProperty("HomeWorld", AnyInst);
        _aidIndexField = aidType.GetField("Index", AnyInst);
        _aidIndexProp = aidType.GetProperty("Index", AnyInst);
        _aidRetainerField = aidType.GetField("Retainer", AnyInst);
        _aidRetainerProp = aidType.GetProperty("Retainer", AnyInst);
        _aidDataIdField = aidType.GetField("DataId", AnyInst);
        _aidDataIdProp = aidType.GetProperty("DataId", AnyInst);
        _aidPlayerNameField = aidType.GetField("PlayerName", AnyInst);
        _aidPlayerNameProp = aidType.GetProperty("PlayerName", AnyInst);
        _aidToNameMethod = aidType.GetMethod("ToName", AnyInst, null, Type.EmptyTypes, null)
            ?? aidType.GetMethod("ToNameWithoutOwnerName", AnyInst, null, Type.EmptyTypes, null);

        var worldType = _aidHomeWorldField?.FieldType ?? _aidHomeWorldProp?.PropertyType;
        if (worldType is not null && !worldType.IsPrimitive)
        {
            _worldIdInnerField = worldType.GetField("Id", AnyInst);
            _worldIdInnerProp = worldType.GetProperty("Id", AnyInst);
        }

        var idxType = _aidIndexField?.FieldType ?? _aidIndexProp?.PropertyType;
        if (idxType is not null && !idxType.IsPrimitive)
        {
            _objIdxInnerField = idxType.GetField("Index", AnyInst);
            _objIdxInnerProp = idxType.GetProperty("Index", AnyInst);
        }

        var npcIdType = _aidDataIdField?.FieldType ?? _aidDataIdProp?.PropertyType;
        if (npcIdType is not null && !npcIdType.IsPrimitive)
        {
            _npcIdInnerField = npcIdType.GetField("Id", AnyInst);
            _npcIdInnerProp = npcIdType.GetProperty("Id", AnyInst);
        }
    }

    private bool TryExtractEditorTarget(object? aidObj, out CustomizePlusEditorTarget target)
    {
        target = default!;
        if (aidObj is null)
            return false;

        var rawType = _aidTypeField?.GetValue(aidObj) ?? _aidTypeProp?.GetValue(aidObj);
        if (rawType is null)
            return false;

        var idType = Convert.ToByte(rawType);
        if (idType is 0 or 6)
            return false;

        var rawKind = _aidKindField?.GetValue(aidObj) ?? _aidKindProp?.GetValue(aidObj);
        var objKind = rawKind is not null ? Convert.ToByte(rawKind) : (byte)0;

        ushort indexOrWorld = 0;
        if (idType is 1 or 2)
        {
            var rawWorld = _aidHomeWorldField?.GetValue(aidObj) ?? _aidHomeWorldProp?.GetValue(aidObj);
            indexOrWorld = ReadUInt16Member(rawWorld, _worldIdInnerField, _worldIdInnerProp);
        }
        else if (idType is 3 or 4)
        {
            var rawIdx = _aidIndexField?.GetValue(aidObj) ?? _aidIndexProp?.GetValue(aidObj);
            indexOrWorld = ReadUInt16Member(rawIdx, _objIdxInnerField, _objIdxInnerProp);
        }
        else if (idType == 5)
        {
            var rawRet = _aidRetainerField?.GetValue(aidObj) ?? _aidRetainerProp?.GetValue(aidObj);
            indexOrWorld = rawRet is not null ? Convert.ToUInt16(rawRet) : (ushort)0;
        }

        var rawDataId = _aidDataIdField?.GetValue(aidObj) ?? _aidDataIdProp?.GetValue(aidObj);
        var dataId = ReadUInt32Member(rawDataId, _npcIdInnerField, _npcIdInnerProp);

        var name = string.Empty;
        if (idType is 1 or 2 or 5)
        {
            var rawPlayerName = _aidPlayerNameField?.GetValue(aidObj) ?? _aidPlayerNameProp?.GetValue(aidObj);
            name = rawPlayerName?.ToString()?.Trim() ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(name) && _aidToNameMethod is not null)
        {
            var toName = _aidToNameMethod.Invoke(aidObj, null)?.ToString()?.Trim() ?? string.Empty;
            if (!toName.Equals("Unknown Object", StringComparison.OrdinalIgnoreCase) &&
                !toName.Equals("Invalid", StringComparison.OrdinalIgnoreCase))
            {
                name = toName;
            }
        }

        target = new CustomizePlusEditorTarget(idType, objKind, indexOrWorld, dataId, name);
        return true;
    }

    private static ushort ReadUInt16Member(object? val, FieldInfo? innerField, PropertyInfo? innerProp)
    {
        if (val is null)
            return 0;
        if (val is ushort u)
            return u;
        if (val.GetType().IsEnum || val is IConvertible)
        {
            try { return Convert.ToUInt16(val); }
            catch { /* fall through */ }
        }
        var inner = innerField?.GetValue(val) ?? innerProp?.GetValue(val);
        return inner is not null ? Convert.ToUInt16(inner) : (ushort)0;
    }

    private static uint ReadUInt32Member(object? val, FieldInfo? innerField, PropertyInfo? innerProp)
    {
        if (val is null)
            return 0;
        if (val is uint u)
            return u;
        if (val.GetType().IsEnum || val is IConvertible)
        {
            try { return Convert.ToUInt32(val); }
            catch { /* fall through */ }
        }
        var inner = innerField?.GetValue(val) ?? innerProp?.GetValue(val);
        return inner is not null ? Convert.ToUInt32(inner) : 0u;
    }

    private static MemberAccessor ResolveMember(Type type, BindingFlags flags, params string[] names)
    {
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var prop = type.GetProperty(name, flags);
            if (prop is not null && prop.GetIndexParameters().Length == 0)
                return new MemberAccessor(prop, null);

            var field = type.GetField(name, flags);
            if (field is not null)
                return new MemberAccessor(null, field);
        }
        return default;
    }

    private static Type? GetMemberType(in MemberAccessor acc) =>
        acc.Property?.PropertyType ?? acc.Field?.FieldType;

    private static bool ReadBoolMember(object? target, in MemberAccessor acc, bool fallback = false)
    {
        var raw = acc.GetValue(target);
        if (raw is bool b)
            return b;
        if (raw is IConvertible)
        {
            try { return Convert.ToBoolean(raw); }
            catch { /* ignore */ }
        }
        return fallback;
    }

    private static Vector3 ReadVector3Member(object? target, in MemberAccessor acc, Vector3 fallback)
    {
        var raw = acc.GetValue(target);
        if (raw is null)
            return fallback;
        if (raw is Vector3 v)
            return v;

        const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var rt = raw.GetType();
        var xRaw = rt.GetField("X", AnyInst)?.GetValue(raw) ?? rt.GetProperty("X", AnyInst)?.GetValue(raw);
        var yRaw = rt.GetField("Y", AnyInst)?.GetValue(raw) ?? rt.GetProperty("Y", AnyInst)?.GetValue(raw);
        var zRaw = rt.GetField("Z", AnyInst)?.GetValue(raw) ?? rt.GetProperty("Z", AnyInst)?.GetValue(raw);
        if (xRaw is not null && yRaw is not null && zRaw is not null)
        {
            try
            {
                return new Vector3(Convert.ToSingle(xRaw), Convert.ToSingle(yRaw), Convert.ToSingle(zRaw));
            }
            catch
            {
                // fall through
            }
        }
        return fallback;
    }

    private void ResetRuntimeReflectionCache()
    {
        _cplusAlcRef = null;
        _editorManagerObj = null;
        _edIsActive = default;
        _edIsPaused = default;
        _edProfile = default;
        _edCharacter = default;
        _edProfUniqueId = default;
        _edProfEnabled = default;
        _edProfChars = default;
        _profileManagerObj = null;
        _pmProfiles = default;
        _templateManagerObj = null;
        _tmTemplates = default;
        _cpProfUniqueId = default;
        _cpProfName = default;
        _cpProfEnabled = default;
        _cpProfType = default;
        _cpProfTemplates = default;
        _cpProfDisabledTemplates = default;
        _cpProfEnabledTemplates = default;
        _cpProfIsTemplateEnabledMethod = null;
        _cpProfIsTemplateDisabledMethod = null;
        _cpTplUniqueId = default;
        _cpTplBones = default;
        _cpTplEnabled = default;
        _cpTplDisabled = default;
        _cpWrapTemplate = default;
        _cpWrapTemplateId = default;
        _cpWrapEnabled = default;
        _cpWrapDisabled = default;
        _cpBtTrans = default;
        _cpBtRot = default;
        _cpBtScale = default;
        _cpBtChildScale = default;
        _cpBtPropTrans = default;
        _cpBtPropRot = default;
        _cpBtPropScale = default;
        _cpBtChildIndep = default;
        _cutsceneServiceObj = null;
        _csGetParentIdxMethod = null;
        _armatureManagerObj = null;
        _amArmatures = default;
        _armProfile = default;
        _armActorId = default;
        _armIsBuilt = default;
        _armIsVisible = default;
        _armIsPendingRebind = default;
        _aidTypeField = null;
        _aidTypeProp = null;
        _aidKindField = null;
        _aidKindProp = null;
        _aidHomeWorldField = null;
        _aidHomeWorldProp = null;
        _aidIndexField = null;
        _aidIndexProp = null;
        _aidRetainerField = null;
        _aidRetainerProp = null;
        _aidDataIdField = null;
        _aidDataIdProp = null;
        _aidPlayerNameField = null;
        _aidPlayerNameProp = null;
        _aidToNameMethod = null;
        _worldIdInnerField = null;
        _worldIdInnerProp = null;
        _objIdxInnerField = null;
        _objIdxInnerProp = null;
        _npcIdInnerField = null;
        _npcIdInnerProp = null;
    }
}
