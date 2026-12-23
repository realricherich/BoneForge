using System.Security.Cryptography;
using System.Text;
using BoneForge.Models;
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
    private readonly Dictionary<Guid, string> _profileHashById = [];
    private readonly Dictionary<Guid, long> _profileRevisionById = [];
    private List<CustomizePlusSavedProfileInfo> _savedProfilesCache = [];
    private string _listSnapshotSignature = string.Empty;
    private long _lastProfileListFetchTick;
    private long _lastLiveSyncTick;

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
            watcher.Changed += (_, _) => _diskChangedPending = true;
            watcher.Created += (_, _) => _diskChangedPending = true;
            watcher.Deleted += (_, _) => _diskChangedPending = true;
            watcher.Renamed += (_, _) => _diskChangedPending = true;
            watcher.EnableRaisingEvents = true;
            _profilesWatcher = watcher;
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus profiles watcher skipped: {ex.Message}");
        }
    }

    public void RefreshAvailability()
    {
        _reportedCache.Clear();
        _profileMetaCache.Clear();
        _profileJsonCache.Clear();
        _lastProfileListFetchTick = 0;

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

        // Avoid heavy IPC calls on every frame; debounce events to 250ms and background polls to 2500ms
        var minIntervalMs = eventTriggered ? 250 : 2500;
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
                        results.Add(new CustomizePlusSavedProfileInfo(
                            item.UniqueId,
                            string.IsNullOrWhiteSpace(item.Name) ? item.UniqueId.ToString("N")[..8] : item.Name.Trim(),
                            item.VirtualPath ?? string.Empty,
                            item.Priority,
                            item.IsEnabled,
                            item.Characters?.Count ?? 0,
                            boneCount,
                            "IPC"));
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
        if (_config.EnableCustomizePlusIntegration && IsAvailable)
        {
            try
            {
                var (code, json) = _getProfileByUniqueId.InvokeFunc(uniqueId);
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                    return json;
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
            var (code, json) = _getProfileByUniqueId.InvokeFunc(uniqueId);
            if (code == 0 && !string.IsNullOrWhiteSpace(json))
            {
                _profileJsonCache[uniqueId] = json;
                var hash = ComputeStableHash(json);
                if (!_profileHashById.TryGetValue(uniqueId, out var prevHash) || !string.Equals(prevHash, hash, StringComparison.Ordinal))
                {
                    _profileHashById[uniqueId] = hash;
                    _profileRevisionById[uniqueId] = (_profileRevisionById.TryGetValue(uniqueId, out var cur) ? cur : 0L) + 1L;
                }
                (name, boneCount) = ParseMetaFromJson(uniqueId, json);
            }
        }
        catch
        {
            // Fall back to short GUID if CustomizePlus profile details aren't exposed
        }

        if (_profileMetaCache.Count > 256)
            _profileMetaCache.Clear();
        var meta = (name, boneCount);
        _profileMetaCache[uniqueId] = meta;
        return meta;
    }

    private void UpdateMetaFromJson(Guid uniqueId, string json)
    {
        var meta = ParseMetaFromJson(uniqueId, json);
        if (_profileMetaCache.Count > 256)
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

    private List<CustomizePlusSavedProfileInfo> LoadSavedProfilesFromDisk()
    {
        var list = new List<CustomizePlusSavedProfileInfo>();
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return list;

        var profilesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "profiles");
        if (!Directory.Exists(profilesDir))
            return list;

        var templatesById = LoadDiskTemplatesById();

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
                    var charCount = obj["Characters"] is JArray chars ? chars.Count : 0;

                    var flattened = FlattenDiskProfileToIpcJson(obj, templatesById);
                    var effectiveRaw = flattened ?? raw;
                    var boneCount = JObject.Parse(effectiveRaw)["Bones"] is JObject bones ? bones.Count : 0;

                    _profileJsonCache[uid] = effectiveRaw;
                    list.Add(new CustomizePlusSavedProfileInfo(
                        uid,
                        name,
                        virtualPath,
                        priority,
                        isEnabled,
                        charCount,
                        boneCount,
                        "Disk"));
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

        return list;
    }

    private Dictionary<Guid, JObject> LoadDiskTemplatesById()
    {
        var map = new Dictionary<Guid, JObject>();
        var templatesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "templates");
        if (!Directory.Exists(templatesDir))
            return map;

        try
        {
            foreach (var file in Directory.EnumerateFiles(templatesDir, "*.json", SearchOption.AllDirectories).Take(500))
            {
                try
                {
                    var obj = JObject.Parse(File.ReadAllText(file));
                    if (Guid.TryParse(obj["UniqueId"]?.ToString(), out var tid) && tid != Guid.Empty)
                        map[tid] = obj;
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
        return map;
    }

    private static string? FlattenDiskProfileToIpcJson(JObject profileObj, Dictionary<Guid, JObject> templatesById)
    {
        if (profileObj["Bones"] is JObject)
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

        var mergedBones = new JObject();
        foreach (var t in tplArr)
        {
            if (!Guid.TryParse(t.ToString(), out var tid) || disabled.Contains(tid))
                continue;
            if (!templatesById.TryGetValue(tid, out var tplObj) || tplObj["Bones"] is not JObject tplBones)
                continue;
            foreach (var prop in tplBones.Properties())
                mergedBones[prop.Name] = prop.Value.DeepClone();
        }

        return new JObject { ["Bones"] = mergedBones }.ToString(Newtonsoft.Json.Formatting.None);
    }

    private string? TryFindDiskProfileJson(Guid uniqueId)
    {
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return null;

        var profilesDir = Path.Combine(_pluginConfigsDir, "CustomizePlus", "profiles");
        if (!Directory.Exists(profilesDir))
            return null;

        var templatesById = LoadDiskTemplatesById();

        var directFile = Path.Combine(profilesDir, $"{uniqueId}.json");
        if (File.Exists(directFile))
        {
            try
            {
                var raw = File.ReadAllText(directFile);
                var obj = JObject.Parse(raw);
                return FlattenDiskProfileToIpcJson(obj, templatesById) ?? raw;
            }
            catch { /* fall through */ }
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(profilesDir, "*.json", SearchOption.AllDirectories).Take(400))
            {
                try
                {
                    var raw = File.ReadAllText(file);
                    var obj = JObject.Parse(raw);
                    if (Guid.TryParse(obj["UniqueId"]?.ToString(), out var parsed) && parsed == uniqueId)
                        return FlattenDiskProfileToIpcJson(obj, templatesById) ?? raw;
                }
                catch
                {
                    // Ignore malformed json
                }
            }
        }
        catch
        {
            // Ignore IO errors
        }

        return null;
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
        _profileHashById.Clear();
        _profileRevisionById.Clear();
        _savedProfilesCache.Clear();
    }
}
