using BoneForge.Models;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Newtonsoft.Json;

namespace BoneForge.Ipc;

/// <summary>
/// Wraps CustomizePlus IPC endpoints so bones injected onto boss/NPC models by BoneForge
/// can be pushed to and adjusted via CustomizePlus temporary profiles.
/// </summary>
public sealed class CustomizePlusIpc : IDisposable
{
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<(int, int)> _getApiVersion;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> _getActiveProfileId;
    private readonly ICallGateSubscriber<ushort, string, (int, Guid?)> _setTemporaryProfile;
    private readonly ICallGateSubscriber<ushort, int> _deleteTemporaryProfile;

    public bool IsAvailable { get; private set; }
    public string ApiVersionText { get; private set; } = "Unavailable";
    public string LastError { get; private set; } = string.Empty;

    public CustomizePlusIpc(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        _log = log;
        _getApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        _getActiveProfileId = pluginInterface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        _setTemporaryProfile = pluginInterface.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter");
        _deleteTemporaryProfile = pluginInterface.GetIpcSubscriber<ushort, int>("CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter");

        RefreshAvailability();
    }

    public void RefreshAvailability()
    {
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
        if (!IsAvailable) return null;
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

    public (bool Success, Guid? ProfileId, string PayloadJson) PushTemporaryProfile(
        ushort objectIndex,
        string characterName,
        IEnumerable<BoneInjectionRule> rules)
    {
        var payloadJson = BuildCustomizePlusProfileJson(characterName, rules);
        if (!IsAvailable)
            return (false, null, payloadJson);

        try
        {
            var (code, guid) = _setTemporaryProfile.InvokeFunc(objectIndex, payloadJson);
            if (code == 0)
                return (true, guid, payloadJson);

            LastError = $"CustomizePlus IPC returned status code {code}.";
            return (false, null, payloadJson);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.Warning($"Failed pushing CustomizePlus temporary profile: {ex.Message}");
            return (false, null, payloadJson);
        }
    }

    public void ClearTemporaryProfile(ushort objectIndex)
    {
        if (!IsAvailable) return;
        try
        {
            _deleteTemporaryProfile.InvokeFunc(objectIndex);
        }
        catch (Exception ex)
        {
            _log.Debug($"ClearTemporaryProfile failed: {ex.Message}");
        }
    }

    public static string BuildCustomizePlusProfileJson(string characterName, IEnumerable<BoneInjectionRule> rules)
    {
        var boneDict = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var rule in rules.Where(r => r.Enabled && r.SyncWithCustomizePlus))
        {
            boneDict[rule.BoneName] = new
            {
                Translation = new { X = rule.LiveTranslation.X, Y = rule.LiveTranslation.Y, Z = rule.LiveTranslation.Z },
                Rotation = new { X = rule.LiveRotationDeg.X, Y = rule.LiveRotationDeg.Y, Z = rule.LiveRotationDeg.Z },
                Scaling = new { X = rule.LiveScale.X, Y = rule.LiveScale.Y, Z = rule.LiveScale.Z },
            };
        }

        var profile = new
        {
            Version = 4,
            Name = $"BoneForge::{characterName}",
            IsEnabled = true,
            Bones = boneDict,
        };

        return JsonConvert.SerializeObject(profile, Formatting.Indented);
    }

    public void Dispose() { }
}
