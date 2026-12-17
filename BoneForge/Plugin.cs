using BoneForge.Ipc;
using BoneForge.Services;
using BoneForge.Windows;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BoneForge;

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
    private readonly PenumbraGlamourerIpc _penumbraGlamourerIpc;
    private readonly PenumbraAnimationDiagnostics _penumbraDiagnostics;
    private readonly BoneInjector _boneInjector;
    private readonly MainWindow _mainWindow;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IFramework framework,
        IObjectTable objectTable,
        ITargetManager targetManager,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        IGameInteropProvider gameInterop,
        IPluginLog pluginLog)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _framework = framework;
        _objectTable = objectTable;

        _config = _pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        _skeletonService = new SkeletonService(pluginLog);
        _penumbraGlamourerIpc = new PenumbraGlamourerIpc(_pluginInterface, _config, dataManager, objectTable, gameInterop, pluginLog);
        _penumbraDiagnostics = new PenumbraAnimationDiagnostics(_pluginInterface, dataManager, _penumbraGlamourerIpc, pluginLog);
        _assetLoader = new GameModelAssetLoader(dataManager, _penumbraGlamourerIpc, pluginLog);
        _modBoneImporter = new ModBoneImporter();
        _customizePlusIpc = new CustomizePlusIpc(_pluginInterface, pluginLog);
        _boneInjector = new BoneInjector(_config, _skeletonService, objectTable, pluginLog);
        _penumbraGlamourerIpc.GlamourerDesignInjected += OnGlamourerDesignInjected;

        _mainWindow = new MainWindow(
            _config,
            _pluginInterface,
            targetManager,
            objectTable,
            _skeletonService,
            _boneInjector,
            _modBoneImporter,
            _customizePlusIpc,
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
        _pluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        _framework.Update += OnFrameworkUpdate;
    }

    private void OnGlamourerDesignInjected(nint actorAddress, byte race, byte sex, byte bodyType, bool wasConvertedNonHuman)
        => _boneInjector.ApplyDefaultBonesForInjectedActor(actorAddress, race, sex, bodyType, wasConvertedNonHuman);

    private void OnCommand(string command, string args) => ToggleMainUi();
    private void ToggleMainUi() => _mainWindow.Toggle();
    private void DrawUi() => _windowSystem.Draw();

    private void OnFrameworkUpdate(IFramework framework)
    {
        _penumbraGlamourerIpc.ProcessAutoGlamourerProfiles(_objectTable, _config);
        _boneInjector.OnFrameworkUpdate();
    }

    public void Dispose()
    {
        _penumbraGlamourerIpc.GlamourerDesignInjected -= OnGlamourerDesignInjected;
        _framework.Update -= OnFrameworkUpdate;
        _pluginInterface.UiBuilder.Draw -= DrawUi;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        _pluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;

        _commandManager.RemoveHandler(CommandName);
        _windowSystem.RemoveAllWindows();

        _mainWindow.Dispose();
        _boneInjector.Dispose();
        _penumbraGlamourerIpc.Dispose();
        _customizePlusIpc.Dispose();
        _skeletonService.Dispose();
    }
}
