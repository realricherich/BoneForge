using BoneForge.Api;
using BoneForge.Externals;
using BoneForge.GameData;
using BoneForge.Runtime;
using BoneForge.Windows;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Newtonsoft.Json;

namespace BoneForge;

/// <summary>
/// Exposes an IPluginConfiguration implementation directly in the entry BoneForge.dll
/// so Dalamud's Assembly.GetCallingAssembly().GetTypes() lookup uses LoadForType&lt;T&gt;()
/// safely even across modular sub-assemblies and legacy config upgrades.
/// </summary>
public sealed class PluginConfigRoot : Configuration
{
}

/// <summary>
/// BoneForge Dalamud Plugin Entry Point.
/// Drop compiled output into %appdata%\XIVLauncher\devPlugins\BoneForge\ to load in-game.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/boneforge";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IFramework _framework;
    private readonly IObjectTable _objectTable;
    private readonly WindowSystem _windowSystem = new("BoneForge");

    private readonly Configuration _config;
    private readonly SkeletonService _skeletonService;
    private readonly GameModelAssetLoader _assetLoader;
    private readonly ModBoneImporter _modBoneImporter;
    private readonly CustomizePlusIpc _customizePlusIpc;
    private readonly CustomizePlusAssignmentRuntime _customizePlusRuntime;
    private readonly PenumbraGlamourerIpc _penumbraGlamourerIpc;
    private readonly PenumbraAnimationRuntime _penumbraAnimationRuntime;
    private readonly PenumbraAnimationDiagnostics _penumbraDiagnostics;
    private readonly CutsceneCameraFaceFocusRuntime _cutsceneCameraRuntime;
    private readonly BoneInjector _boneInjector;
    private readonly MainWindow _mainWindow;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IObjectTable objectTable,
        ITargetManager targetManager,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        ISigScanner sigScanner,
        IGameInteropProvider gameInterop,
        IPluginLog pluginLog)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _framework = framework;
        _objectTable = objectTable;

        _config = LoadConfigurationSafe(_pluginInterface, pluginLog);

        _skeletonService = new SkeletonService(pluginLog);
        _penumbraGlamourerIpc = new PenumbraGlamourerIpc(_pluginInterface, _config, dataManager, objectTable, pluginLog);
        _penumbraAnimationRuntime = new PenumbraAnimationRuntime(_config, dataManager, objectTable, gameInterop, pluginLog, _penumbraGlamourerIpc);
        _penumbraDiagnostics = new PenumbraAnimationDiagnostics(_pluginInterface, dataManager, _penumbraGlamourerIpc, pluginLog);
        _assetLoader = new GameModelAssetLoader(dataManager, _penumbraGlamourerIpc, pluginLog);
        _modBoneImporter = new ModBoneImporter(BodyModPacks.ResolvePack);
        _customizePlusIpc = new CustomizePlusIpc(_pluginInterface, _config, pluginLog);
        _customizePlusRuntime = new CustomizePlusAssignmentRuntime(_config, _customizePlusIpc, _skeletonService, objectTable, dataManager, pluginLog);
        _cutsceneCameraRuntime = new CutsceneCameraFaceFocusRuntime(
            _config,
            clientState,
            condition,
            objectTable,
            sigScanner,
            gameInterop,
            _skeletonService,
            _customizePlusIpc,
            _customizePlusRuntime,
            _penumbraGlamourerIpc,
            pluginLog);
        _customizePlusRuntime.RequestActorRedraw = _penumbraGlamourerIpc.TriggerSafeObjectRedraw;
        _customizePlusRuntime.GetCutsceneParentIndex = _penumbraGlamourerIpc.GetCutsceneParentIndex;
        _customizePlusRuntime.IsActorDrawBusy = _penumbraAnimationRuntime.IsActorDrawBusy;
        _penumbraGlamourerIpc.IsActorDrawBusy = _penumbraAnimationRuntime.IsActorDrawBusy;
        _penumbraAnimationRuntime.BeforeRender = OnBeforeRenderFrame;
        _penumbraAnimationRuntime.AfterRender = OnAfterRenderFrame;
        _penumbraAnimationRuntime.OnCharacterBaseDestroyed = _customizePlusRuntime.OnDrawObjectDestroyed;
        _penumbraAnimationRuntime.OnCharacterBaseCreated = _customizePlusRuntime.OnDrawObjectCreated;
        _boneInjector = new BoneInjector(_config, _skeletonService, objectTable, pluginLog);

        _mainWindow = new MainWindow(
            _config,
            _pluginInterface,
            targetManager,
            objectTable,
            dataManager,
            _skeletonService,
            _boneInjector,
            _modBoneImporter,
            _customizePlusIpc,
            _customizePlusRuntime,
            _penumbraGlamourerIpc,
            _penumbraDiagnostics,
            textureProvider,
            _assetLoader);

        _windowSystem.AddWindow(_mainWindow);

        _commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the BoneForge boss/demi-human skeleton bone editor & injector window.",
        });

        _pluginInterface.UiBuilder.Draw += DrawUi;
        _pluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        _pluginInterface.UiBuilder.OpenConfigUi += OpenSettingsUi;
        _framework.Update += OnFrameworkUpdate;
    }

    private static PluginConfigRoot LoadConfigurationSafe(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        try
        {
            if (pluginInterface.GetPluginConfig() is PluginConfigRoot loadedRoot)
                return loadedRoot;

            if (pluginInterface.GetPluginConfig() is Configuration legacyConfig)
            {
                var rawLegacy = JsonConvert.SerializeObject(legacyConfig);
                return JsonConvert.DeserializeObject<PluginConfigRoot>(rawLegacy) ?? new PluginConfigRoot();
            }
        }
        catch (Exception ex)
        {
            log.Warning($"Dalamud GetPluginConfig() failed ({ex.Message}); attempting direct JSON recovery.");
        }

        try
        {
            var cfgFile = pluginInterface.ConfigFile;
            if (cfgFile.Exists)
            {
                var json = File.ReadAllText(cfgFile.FullName);
                var recovered = JsonConvert.DeserializeObject<PluginConfigRoot>(json, new JsonSerializerSettings
                {
                    TypeNameHandling = TypeNameHandling.None,
                    Error = (_, args) => args.ErrorContext.Handled = true,
                });
                if (recovered is not null)
                    return recovered;
            }
        }
        catch (Exception ex)
        {
            log.Warning($"Fallback JSON config recovery failed ({ex.Message}); starting with fresh configuration.");
        }

        return new PluginConfigRoot();
    }

    private int _lastSavedDesignSyncRev = 0;
    private long _lastSavedCPlusConfigRev = 0;

    private void OnCommand(string command, string args) => ToggleMainUi();
    private void ToggleMainUi() => _mainWindow.Toggle();
    private void OpenSettingsUi() => _mainWindow.OpenSettings();
    private void DrawUi() => _windowSystem.Draw();

    private void OnFrameworkUpdate(IFramework framework)
    {
        _penumbraAnimationRuntime.ProcessAutoGlamourerProfiles(_objectTable, _config);
        if (_lastSavedDesignSyncRev != _penumbraGlamourerIpc.DesignSyncRevision)
        {
            _lastSavedDesignSyncRev = _penumbraGlamourerIpc.DesignSyncRevision;
            _pluginInterface.SavePluginConfig(_config);
        }
        _customizePlusRuntime.ProcessFrameworkUpdate();
        if (_lastSavedCPlusConfigRev != _customizePlusRuntime.ConfigSyncRevision)
        {
            _lastSavedCPlusConfigRev = _customizePlusRuntime.ConfigSyncRevision;
            _pluginInterface.SavePluginConfig(_config);
        }
        _boneInjector.OnFrameworkUpdate();
    }

    private void OnBeforeRenderFrame()
    {
        _customizePlusRuntime.ApplyAllDirectFallbackForRender();
        _cutsceneCameraRuntime.RefreshAfterBoneUpdates();
    }

    private void OnAfterRenderFrame()
    {
        _cutsceneCameraRuntime.CaptureRenderedFacesAfterRender();
        _customizePlusRuntime.RestoreAllDirectFallbackAfterRender();
    }

    public void Dispose()
    {
        _framework.Update -= OnFrameworkUpdate;
        _pluginInterface.UiBuilder.Draw -= DrawUi;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        _pluginInterface.UiBuilder.OpenConfigUi -= OpenSettingsUi;

        _commandManager.RemoveHandler(CommandName);
        _windowSystem.RemoveAllWindows();

        if (ReferenceEquals(_penumbraAnimationRuntime.BeforeRender?.Target, this))
            _penumbraAnimationRuntime.BeforeRender = null;
        if (ReferenceEquals(_penumbraAnimationRuntime.AfterRender?.Target, this))
            _penumbraAnimationRuntime.AfterRender = null;
        if (ReferenceEquals(_penumbraAnimationRuntime.OnCharacterBaseDestroyed?.Target, _customizePlusRuntime))
            _penumbraAnimationRuntime.OnCharacterBaseDestroyed = null;
        if (ReferenceEquals(_penumbraAnimationRuntime.OnCharacterBaseCreated?.Target, _customizePlusRuntime))
            _penumbraAnimationRuntime.OnCharacterBaseCreated = null;
        _customizePlusRuntime.RequestActorRedraw = null;
        _customizePlusRuntime.GetCutsceneParentIndex = null;
        _customizePlusRuntime.IsActorDrawBusy = null;
        _penumbraGlamourerIpc.IsActorDrawBusy = null;

        _mainWindow.Dispose();
        _boneInjector.Dispose();
        _cutsceneCameraRuntime.Dispose();
        _customizePlusRuntime.Dispose();
        _penumbraAnimationRuntime.Dispose();
        _penumbraGlamourerIpc.Dispose();
        _customizePlusIpc.Dispose();
        _skeletonService.Dispose();
    }
}
