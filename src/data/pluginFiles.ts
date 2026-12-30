import slnRaw from '../../BoneForge/BoneForge.sln?raw';
import csprojRaw from '../../BoneForge/BoneForge.csproj?raw';
import modulePropsRaw from '../../BoneForge/BoneForge.Module.props?raw';
import manifestRaw from '../../BoneForge/BoneForge.json?raw';
import pluginRaw from '../../BoneForge/Plugin.cs?raw';

import apiCsprojRaw from '../../BoneForge/Api/BoneForge.Api.csproj?raw';
import cplusIpcRaw from '../../BoneForge/Api/CustomizePlusIpc.cs?raw';
import penumbraGlamourerRaw from '../../BoneForge/Api/PenumbraGlamourerIpc.cs?raw';
import penumbraTempModRaw from '../../BoneForge/Api/PenumbraTempModService.cs?raw';
import glamourerDesignRaw from '../../BoneForge/Api/GlamourerDesignService.cs?raw';

import externalsCsprojRaw from '../../BoneForge/Externals/BoneForge.Externals.csproj?raw';
import glamourerCodecRaw from '../../BoneForge/Externals/GlamourerDesignCodec.cs?raw';
import havokReaderRaw from '../../BoneForge/Externals/HavokBinaryReader.cs?raw';
import havokAnimRaw from '../../BoneForge/Externals/HavokBinaryReader.Animations.cs?raw';
import havokMeshRaw from '../../BoneForge/Externals/HavokBinaryReader.Meshes.cs?raw';
import importerRaw from '../../BoneForge/Externals/ModBoneImporter.cs?raw';

import gameDataCsprojRaw from '../../BoneForge/GameData/BoneForge.GameData.csproj?raw';
import modPacksRaw from '../../BoneForge/GameData/BodyModPacks.cs?raw';
import demihumanRaw from '../../BoneForge/GameData/DemihumanCatalog.cs?raw';
import raceGenderRaw from '../../BoneForge/GameData/RaceGenderCatalog.cs?raw';
import assetLoaderRaw from '../../BoneForge/GameData/GameModelAssetLoader.cs?raw';
import assetLoaderSheetsRaw from '../../BoneForge/GameData/GameModelAssetLoader.Sheets.cs?raw';
import assetLoaderMeshRaw from '../../BoneForge/GameData/GameModelAssetLoader.MeshAndTextures.cs?raw';

import modelsCsprojRaw from '../../BoneForge/Models/BoneForge.Models.csproj?raw';
import configRaw from '../../BoneForge/Models/Configuration.cs?raw';
import boneDefRaw from '../../BoneForge/Models/BoneDefinition.cs?raw';
import canonicalBonesRaw from '../../BoneForge/Models/CanonicalBoneLayout.cs?raw';
import viewerModelsRaw from '../../BoneForge/Models/ViewerAndRuntimeModels.cs?raw';
import cplusModelsRaw from '../../BoneForge/Models/CustomizePlusAssignmentModels.cs?raw';

import runtimeCsprojRaw from '../../BoneForge/Runtime/BoneForge.Runtime.csproj?raw';
import injectorRaw from '../../BoneForge/Runtime/BoneInjector.cs?raw';
import skeletonSvcRaw from '../../BoneForge/Runtime/SkeletonService.cs?raw';
import skinnedMeshRaw from '../../BoneForge/Runtime/SkinnedPreviewMesh.cs?raw';
import penumbraDiagRaw from '../../BoneForge/Runtime/PenumbraAnimationDiagnostics.cs?raw';
import penumbraAnimRuntimeRaw from '../../BoneForge/Runtime/PenumbraAnimationRuntime.cs?raw';
import cplusRuntimeRaw from '../../BoneForge/Runtime/CustomizePlusAssignmentRuntime.cs?raw';
import cutsceneCamRuntimeRaw from '../../BoneForge/Runtime/CutsceneCameraFaceFocusRuntime.cs?raw';

import windowsCsprojRaw from '../../BoneForge/Windows/BoneForge.Windows.csproj?raw';
import modelViewerRaw from '../../BoneForge/Windows/ModelViewerWidget.cs?raw';
import mainWindowRaw from '../../BoneForge/Windows/MainWindow.cs?raw';
import npcProfilesTabRaw from '../../BoneForge/Windows/MainWindow.NpcProfilesTab.cs?raw';
import customizePlusTabRaw from '../../BoneForge/Windows/MainWindow.CustomizePlusTab.cs?raw';
import modelViewerTabRaw from '../../BoneForge/Windows/MainWindow.ModelViewerTab.cs?raw';
import diagnosticsTabRaw from '../../BoneForge/Windows/MainWindow.DiagnosticsTab.cs?raw';
import settingsTabRaw from '../../BoneForge/Windows/MainWindow.SettingsTab.cs?raw';

import readmeRaw from '../../README.md?raw';

import type {PluginSourceFile} from '../types/boneforge';

export const PLUGIN_SOURCE_FILES: PluginSourceFile[] = [
  {
    path: 'README.md',
    name: 'README.md',
    language: 'markdown',
    description: 'Third-party plugin repository URL, drop-in zip update, and feature overview.',
    content: readmeRaw,
  },
  {
    path: 'BoneForge/BoneForge.sln',
    name: 'BoneForge.sln',
    language: 'sln',
    description: 'Visual Studio / dotnet solution file.',
    content: slnRaw,
  },
  {
    path: 'BoneForge/BoneForge.csproj',
    name: 'BoneForge.csproj',
    language: 'xml',
    description: 'Entry Dalamud.NET.Sdk 15 (.NET 10) project referencing all 6 domain module assemblies.',
    content: csprojRaw,
  },
  {
    path: 'BoneForge/BoneForge.Module.props',
    name: 'BoneForge.Module.props',
    language: 'xml',
    description: 'Shared MSBuild props & Dalamud/Lumina/FFXIVClientStructs references for modular DLLs.',
    content: modulePropsRaw,
  },
  {
    path: 'BoneForge/BoneForge.json',
    name: 'BoneForge.json',
    language: 'json',
    description: 'Dalamud plugin manifest read by /xldev Dev Plugins.',
    content: manifestRaw,
  },
  {
    path: 'BoneForge/Plugin.cs',
    name: 'Plugin.cs',
    language: 'csharp',
    description: 'IDalamudPlugin entry point, /boneforge command, and Framework.Update hook.',
    content: pluginRaw,
  },

  // Api/
  {
    path: 'BoneForge/Api/BoneForge.Api.csproj',
    name: 'BoneForge.Api.csproj',
    language: 'xml',
    description: 'Module project compiling Penumbra/Glamourer/Customize+ IPC into BoneForge.Api.dll.',
    content: apiCsprojRaw,
  },
  {
    path: 'BoneForge/Api/CustomizePlusIpc.cs',
    name: 'CustomizePlusIpc.cs',
    language: 'csharp',
    description: 'Customize+ IPC client for profile discovery, JSON retrieval, and temporary profile injection/removal.',
    content: cplusIpcRaw,
  },
  {
    path: 'BoneForge/Api/PenumbraGlamourerIpc.cs',
    name: 'PenumbraGlamourerIpc.cs',
    language: 'csharp',
    description: 'Core Penumbra & Glamourer IPC subscribers, lifecycle, and collection queries.',
    content: penumbraGlamourerRaw,
  },
  {
    path: 'BoneForge/Api/PenumbraTempModService.cs',
    name: 'PenumbraTempModService.cs',
    language: 'csharp',
    description: 'Temporary Penumbra mod redirects, skeleton swaps, body kit detection, and temp settings.',
    content: penumbraTempModRaw,
  },
  {
    path: 'BoneForge/Api/GlamourerDesignService.cs',
    name: 'GlamourerDesignService.cs',
    language: 'csharp',
    description: 'Glamourer design scanning, live file watching, compilation, apply/revert state calls.',
    content: glamourerDesignRaw,
  },

  // Externals/
  {
    path: 'BoneForge/Externals/BoneForge.Externals.csproj',
    name: 'BoneForge.Externals.csproj',
    language: 'xml',
    description: 'Module project compiling Havok, Glamourer codec & mod importers into BoneForge.Externals.dll.',
    content: externalsCsprojRaw,
  },
  {
    path: 'BoneForge/Externals/GlamourerDesignCodec.cs',
    name: 'GlamourerDesignCodec.cs',
    language: 'csharp',
    description: 'Base64 / GZip / JSON codec for Glamourer design payloads and share strings.',
    content: glamourerCodecRaw,
  },
  {
    path: 'BoneForge/Externals/HavokBinaryReader.cs',
    name: 'HavokBinaryReader.cs',
    language: 'csharp',
    description: 'Core Havok packfile parser (.sklb/.pap/.hkx) and binary helpers.',
    content: havokReaderRaw,
  },
  {
    path: 'BoneForge/Externals/HavokBinaryReader.Animations.cs',
    name: 'HavokBinaryReader.Animations.cs',
    language: 'csharp',
    description: 'Havok skeleton extraction, animation bindings, and compressed spline decoders.',
    content: havokAnimRaw,
  },
  {
    path: 'BoneForge/Externals/HavokBinaryReader.Meshes.cs',
    name: 'HavokBinaryReader.Meshes.cs',
    language: 'csharp',
    description: 'FFXIV binary .mdl and .phyb metadata and vertex bone-weight extractors.',
    content: havokMeshRaw,
  },
  {
    path: 'BoneForge/Externals/ModBoneImporter.cs',
    name: 'ModBoneImporter.cs',
    language: 'csharp',
    description: 'Parses .sklb, .pmp, .ttmp2, .mdl, .tex, CustomizePlus JSON, and body mod packs.',
    content: importerRaw,
  },

  // GameData/
  {
    path: 'BoneForge/GameData/BoneForge.GameData.csproj',
    name: 'BoneForge.GameData.csproj',
    language: 'xml',
    description: 'Module project compiling Lumina catalogs & asset loaders into BoneForge.GameData.dll.',
    content: gameDataCsprojRaw,
  },
  {
    path: 'BoneForge/GameData/BodyModPacks.cs',
    name: 'BodyModPacks.cs',
    language: 'csharp',
    description: 'Bibo+, YAS, IVCS2, TBSE, Gen3 packs & Titania/Hydaelyn/Venat/Emet-Selch/Athena presets.',
    content: modPacksRaw,
  },
  {
    path: 'BoneForge/GameData/DemihumanCatalog.cs',
    name: 'DemihumanCatalog.cs',
    language: 'csharp',
    description: 'Catalog of Demi-Humans and normal story NPCs across FFXIV expansions with Human base kits.',
    content: demihumanRaw,
  },
  {
    path: 'BoneForge/GameData/RaceGenderCatalog.cs',
    name: 'RaceGenderCatalog.cs',
    language: 'csharp',
    description: 'All FFXIV clans, genders, Children/Elderly NPCs, Minions, Mounts, Fashion Accessories & Untargetable classifier.',
    content: raceGenderRaw,
  },
  {
    path: 'BoneForge/GameData/GameModelAssetLoader.cs',
    name: 'GameModelAssetLoader.cs',
    language: 'csharp',
    description: 'Live DrawObject and model asset loader coordinator & cache.',
    content: assetLoaderRaw,
  },
  {
    path: 'BoneForge/GameData/GameModelAssetLoader.Sheets.cs',
    name: 'GameModelAssetLoader.Sheets.cs',
    language: 'csharp',
    description: 'Lumina ENpcBase / ModelChara / Demi-Human Excel database scanners.',
    content: assetLoaderSheetsRaw,
  },
  {
    path: 'BoneForge/GameData/GameModelAssetLoader.MeshAndTextures.cs',
    name: 'GameModelAssetLoader.MeshAndTextures.cs',
    language: 'csharp',
    description: 'DX11 .mdl/.mtrl/.tex decoders, Body Mod skin replacement & Dawntrail ColorSet processing.',
    content: assetLoaderMeshRaw,
  },

  // Models/
  {
    path: 'BoneForge/Models/BoneForge.Models.csproj',
    name: 'BoneForge.Models.csproj',
    language: 'xml',
    description: 'Layer 0 module project compiling configuration, DTOs & contracts into BoneForge.Models.dll.',
    content: modelsCsprojRaw,
  },
  {
    path: 'BoneForge/Models/Configuration.cs',
    name: 'Configuration.cs',
    language: 'csharp',
    description: 'Persistent plugin settings, Glamourer NPC profiles, and Customize+ group/entity assignments.',
    content: configRaw,
  },
  {
    path: 'BoneForge/Models/BoneDefinition.cs',
    name: 'BoneDefinition.cs',
    language: 'csharp',
    description: 'BoneInjectionRule, ActorBoneProfile & GlamourerNpcProfile data models.',
    content: boneDefRaw,
  },
  {
    path: 'BoneForge/Models/CanonicalBoneLayout.cs',
    name: 'CanonicalBoneLayout.cs',
    language: 'csharp',
    description: 'Canonical FFXIV human skeleton parent hierarchy and bone parent inference.',
    content: canonicalBonesRaw,
  },
  {
    path: 'BoneForge/Models/ViewerAndRuntimeModels.cs',
    name: 'ViewerAndRuntimeModels.cs',
    language: 'csharp',
    description: 'Shared 3D preview, mod import, runtime status, and IPenumbraPathResolver contracts.',
    content: viewerModelsRaw,
  },
  {
    path: 'BoneForge/Models/CustomizePlusAssignmentModels.cs',
    name: 'CustomizePlusAssignmentModels.cs',
    language: 'csharp',
    description: 'Group and per-entity Customize+ assignment models and enums.',
    content: cplusModelsRaw,
  },

  // Runtime/
  {
    path: 'BoneForge/Runtime/BoneForge.Runtime.csproj',
    name: 'BoneForge.Runtime.csproj',
    language: 'xml',
    description: 'Module project compiling Havok animation runtime, hooks & rasterizer into BoneForge.Runtime.dll.',
    content: runtimeCsprojRaw,
  },
  {
    path: 'BoneForge/Runtime/BoneInjector.cs',
    name: 'BoneInjector.cs',
    language: 'csharp',
    description: 'Coordinates per-frame bone injection across live actors and selected catalog models.',
    content: injectorRaw,
  },
  {
    path: 'BoneForge/Runtime/SkeletonService.cs',
    name: 'SkeletonService.cs',
    language: 'csharp',
    description: 'Unsafe FFXIVClientStructs CharacterBase/PartialSkeleton/hkaPose memory inspector & bone transform writer.',
    content: skeletonSvcRaw,
  },
  {
    path: 'BoneForge/Runtime/SkinnedPreviewMesh.cs',
    name: 'SkinnedPreviewMesh.cs',
    language: 'csharp',
    description: 'Z-buffered LBS rasterizer with live Body Mod proportions, weight heatmap, and per-part visibility.',
    content: skinnedMeshRaw,
  },
  {
    path: 'BoneForge/Runtime/PenumbraAnimationDiagnostics.cs',
    name: 'PenumbraAnimationDiagnostics.cs',
    language: 'csharp',
    description: 'Penumbra collection scanner for skeleton, PAP, MDL, PHYB, TMB, and manipulation conflicts.',
    content: penumbraDiagRaw,
  },
  {
    path: 'BoneForge/Runtime/PenumbraAnimationRuntime.cs',
    name: 'PenumbraAnimationRuntime.cs',
    language: 'csharp',
    description: 'CharacterBase creation hooks, PAP/TMB routing, Havok animation retargeting & facial bone folding.',
    content: penumbraAnimRuntimeRaw,
  },
  {
    path: 'BoneForge/Runtime/CustomizePlusAssignmentRuntime.cs',
    name: 'CustomizePlusAssignmentRuntime.cs',
    language: 'csharp',
    description: 'Live Customize+ temporary profile injector and direct Havok fallback for non-ICharacter objects.',
    content: cplusRuntimeRaw,
  },
  {
    path: 'BoneForge/Runtime/CutsceneCameraFaceFocusRuntime.cs',
    name: 'CutsceneCameraFaceFocusRuntime.cs',
    language: 'csharp',
    description: 'Stationary cutscene camera speaker face-focus and smooth Point A -> Point B pan runtime.',
    content: cutsceneCamRuntimeRaw,
  },

  // Windows/
  {
    path: 'BoneForge/Windows/BoneForge.Windows.csproj',
    name: 'BoneForge.Windows.csproj',
    language: 'xml',
    description: 'Module project compiling ImGui plugin windows & 3D widget into BoneForge.Windows.dll.',
    content: windowsCsprojRaw,
  },
  {
    path: 'BoneForge/Windows/ModelViewerWidget.cs',
    name: 'ModelViewerWidget.cs',
    language: 'csharp',
    description: '2-pane interactive 3D model viewer with cloth toggles, Body Mod smallclothes, and live Glamourer preview.',
    content: modelViewerRaw,
  },
  {
    path: 'BoneForge/Windows/MainWindow.cs',
    name: 'MainWindow.cs',
    language: 'csharp',
    description: 'Main Boneforge window shell, tab navigation, inspection context builder, and modals.',
    content: mainWindowRaw,
  },
  {
    path: 'BoneForge/Windows/MainWindow.NpcProfilesTab.cs',
    name: 'MainWindow.NpcProfilesTab.cs',
    language: 'csharp',
    description: 'NPC Profiles & Datapath Race Swapper UI.',
    content: npcProfilesTabRaw,
  },
  {
    path: 'BoneForge/Windows/MainWindow.CustomizePlusTab.cs',
    name: 'MainWindow.CustomizePlusTab.cs',
    language: 'csharp',
    description: 'Penumbra-style Customize+ Group Assignments & Entity-to-Race/Gender UI.',
    content: customizePlusTabRaw,
  },
  {
    path: 'BoneForge/Windows/MainWindow.ModelViewerTab.cs',
    name: 'MainWindow.ModelViewerTab.cs',
    language: 'csharp',
    description: 'Model Viewer tab with live/catalog directory & Body Mod conversion controls.',
    content: modelViewerTabRaw,
  },
  {
    path: 'BoneForge/Windows/MainWindow.DiagnosticsTab.cs',
    name: 'MainWindow.DiagnosticsTab.cs',
    language: 'csharp',
    description: 'Mod & Animation Diagnostics report table and collection selector.',
    content: diagnosticsTabRaw,
  },
  {
    path: 'BoneForge/Windows/MainWindow.SettingsTab.cs',
    name: 'MainWindow.SettingsTab.cs',
    language: 'csharp',
    description: 'General Boneforge, Glamourer, Penumbra, and Customize+ settings panel.',
    content: settingsTabRaw,
  },
];
