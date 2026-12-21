using BoneForge.Models;
using Dalamud.Configuration;

namespace BoneForge;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // BoneForge Core & UI Settings
    public bool EnableNpcProfileAutoApply { get; set; } = true;
    public bool AutoApplyEnabled { get; set; } = true;
    public bool EnableDemiHumanAnimationTranslation { get; set; } = true;
    public bool EnableFacialAnimationTranslation { get; set; } = true;
    public bool AutoFollowGameTarget { get; set; } = true;
    public bool ShowInjectedBonesInOverlay { get; set; } = false;
    public bool OverwriteOnImport { get; set; } = true;
    public bool DiagnosticsAutoScan { get; set; } = true;
    public string LastImportDirectory { get; set; } = string.Empty;

    // Glamourer Integration Settings
    public bool EnableGlamourerIntegration { get; set; } = true;
    public bool SyncGlamourerDesignsLive { get; set; } = true;
    public bool AutoRedrawOnDesignSync { get; set; } = true;
    public bool GlamourerBoneSafeMode { get; set; } = true;
    public bool GlamourerForceHumanModelId { get; set; } = true;
    public bool GlamourerCutsceneSafeMode { get; set; } = true;
    public bool DefaultApplyEquipment { get; set; } = true;
    public bool DefaultApplyCustomization { get; set; } = true;

    // Penumbra & Customize+ Integration Settings
    public bool EnablePenumbraTempMods { get; set; } = true;
    public bool EnablePenumbraAnimPathRouting { get; set; } = true;
    public bool EnableDesignModOverrides { get; set; } = true;
    public bool EnableCustomizePlusIntegration { get; set; } = true;

    public List<ActorBoneProfile> Profiles { get; set; } = [];
    public List<GlamourerNpcProfile> GlamourerProfiles { get; set; } = [];
}
