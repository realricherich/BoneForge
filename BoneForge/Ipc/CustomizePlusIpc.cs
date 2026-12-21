using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace BoneForge.Ipc;

public sealed record CustomizePlusReportedProfile(
    bool HasActiveProfile,
    Guid? ProfileId,
    string ProfileName,
    int BoneCount);

/// <summary>
/// Read-only CustomizePlus IPC observer.
/// BoneForge never pushes, creates, or overwrites CustomizePlus profiles; it only reads what CustomizePlus reports.
/// </summary>
public sealed class CustomizePlusIpc : IDisposable
{
    private readonly Configuration _config;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<(int, int)> _getApiVersion;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> _getActiveProfileId;
    private readonly ICallGateSubscriber<Guid, (int, string?)> _getProfileByUniqueId;

    private readonly Dictionary<ushort, (long Tick, CustomizePlusReportedProfile Summary)> _reportedCache = [];
    private readonly Dictionary<Guid, (string Name, int BoneCount)> _profileMetaCache = [];

    public bool IsAvailable { get; private set; }
    public string ApiVersionText { get; private set; } = "Unavailable";
    public string LastError { get; private set; } = string.Empty;

    public CustomizePlusIpc(IDalamudPluginInterface pluginInterface, Configuration config, IPluginLog log)
    {
        _config = config;
        _log = log;
        _getApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        _getActiveProfileId = pluginInterface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        _getProfileByUniqueId = pluginInterface.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId");

        RefreshAvailability();
    }

    public void RefreshAvailability()
    {
        _reportedCache.Clear();
        _profileMetaCache.Clear();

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
            IsAvailable = major > 0;
            ApiVersionText = $"v{major}.{minor}";
            LastError = string.Empty;
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            ApiVersionText = "Not Installed / Inactive";
            LastError = ex.Message;
        }
    }

    public Guid? GetActiveProfileId(ushort objectIndex)
    {
        if (!_config.EnableCustomizePlusIntegration || !IsAvailable) return null;
        try
        {
            var (code, id) = _getActiveProfileId.InvokeFunc(objectIndex);
            return code == 0 ? id : null;
        }
        catch (Exception ex)
        {
            _log.Debug($"CustomizePlus GetActiveProfileId failed: {ex.Message}");
            return null;
        }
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

    private (string Name, int BoneCount) ResolveProfileMetadata(Guid uniqueId)
    {
        if (_profileMetaCache.TryGetValue(uniqueId, out var cached))
            return cached;

        var name = uniqueId.ToString("N")[..8];
        var boneCount = 0;

        try
        {
            var (code, json) = _getProfileByUniqueId.InvokeFunc(uniqueId);
            if (code == 0 && !string.IsNullOrWhiteSpace(json))
            {
                var obj = JObject.Parse(json);
                var parsedName = obj["Name"]?.ToString();
                if (!string.IsNullOrWhiteSpace(parsedName))
                    name = parsedName.Trim();
                if (obj["Bones"] is JObject bonesObj)
                    boneCount = bonesObj.Count;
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

    public void Dispose()
    {
        _reportedCache.Clear();
        _profileMetaCache.Clear();
    }
}
