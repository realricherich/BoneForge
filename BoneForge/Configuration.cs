using BoneForge.Models;
using Dalamud.Configuration;

namespace BoneForge;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool AutoApplyEnabled { get; set; } = true;
    public bool AutoPushCustomizePlusIpc { get; set; } = true;
    public bool ShowInjectedBonesInOverlay { get; set; } = false;
    public string LastImportDirectory { get; set; } = string.Empty;

    public List<ActorBoneProfile> Profiles { get; set; } = [];
    public List<GlamourerNpcProfile> GlamourerProfiles { get; set; } = [];
}

