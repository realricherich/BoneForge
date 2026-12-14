import slnRaw from '../../BoneForge/BoneForge.sln?raw';
import csprojRaw from '../../BoneForge/BoneForge.csproj?raw';
import manifestRaw from '../../BoneForge/BoneForge.json?raw';
import pluginRaw from '../../BoneForge/Plugin.cs?raw';
import configRaw from '../../BoneForge/Configuration.cs?raw';
import boneDefRaw from '../../BoneForge/Models/BoneDefinition.cs?raw';
import modPacksRaw from '../../BoneForge/Models/BodyModPacks.cs?raw';
import demihumanRaw from '../../BoneForge/Models/DemihumanCatalog.cs?raw';
import skeletonSvcRaw from '../../BoneForge/Services/SkeletonService.cs?raw';
import skinnedMeshRaw from '../../BoneForge/Services/SkinnedPreviewMesh.cs?raw';
import assetLoaderRaw from '../../BoneForge/Services/GameModelAssetLoader.cs?raw';
import importerRaw from '../../BoneForge/Services/ModBoneImporter.cs?raw';
import injectorRaw from '../../BoneForge/Services/BoneInjector.cs?raw';
import ipcRaw from '../../BoneForge/Ipc/CustomizePlusIpc.cs?raw';
import penumbraGlamourerRaw from '../../BoneForge/Ipc/PenumbraGlamourerIpc.cs?raw';
import mainWindowRaw from '../../BoneForge/Windows/MainWindow.cs?raw';
import modelViewerRaw from '../../BoneForge/Windows/ModelViewerWidget.cs?raw';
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
    description: 'Dalamud.NET.Sdk 15 / API 15 (.NET 10) project configuration.',
    content: csprojRaw,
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
  {
    path: 'BoneForge/Configuration.cs',
    name: 'Configuration.cs',
    language: 'csharp',
    description: 'Persistent plugin settings and Glamourer NPC profiles.',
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
    path: 'BoneForge/Models/BodyModPacks.cs',
    name: 'BodyModPacks.cs',
    language: 'csharp',
    description: 'Bibo+, YAS, IVCS2, TBSE, Gen3 packs & Titania/Hydaelyn/Venat/Emet-Selch/Athena presets.',
    content: modPacksRaw,
  },
  {
    path: 'BoneForge/Models/DemihumanCatalog.cs',
    name: 'DemihumanCatalog.cs',
    language: 'csharp',
    description: 'Catalog of Demi-Humans and normal story NPCs across FFXIV expansions with Human base kits.',
    content: demihumanRaw,
  },
  {
    path: 'BoneForge/Services/SkeletonService.cs',
    name: 'SkeletonService.cs',
    language: 'csharp',
    description: 'Unsafe FFXIVClientStructs CharacterBase/PartialSkeleton/hkaPose memory inspector & catalog snapshot builder.',
    content: skeletonSvcRaw,
  },
  {
    path: 'BoneForge/Services/SkinnedPreviewMesh.cs',
    name: 'SkinnedPreviewMesh.cs',
    language: 'csharp',
    description: 'Z-buffered LBS rasterizer with live Body Mod proportions, weight heatmap, and per-part visibility.',
    content: skinnedMeshRaw,
  },
  {
    path: 'BoneForge/Services/GameModelAssetLoader.cs',
    name: 'GameModelAssetLoader.cs',
    language: 'csharp',
    description: 'Live DrawObject + Excel/Penumbra/Glamourer .mdl/.mtrl/.tex asset loader with smallclothes & body mod injection.',
    content: assetLoaderRaw,
  },
  {
    path: 'BoneForge/Services/ModBoneImporter.cs',
    name: 'ModBoneImporter.cs',
    language: 'csharp',
    description: 'Parses .sklb, .pmp, .ttmp2, .mdl, .tex, CustomizePlus JSON, and body mod packs.',
    content: importerRaw,
  },
  {
    path: 'BoneForge/Services/BoneInjector.cs',
    name: 'BoneInjector.cs',
    language: 'csharp',
    description: 'Coordinates per-frame bone injection across live actors and selected catalog models.',
    content: injectorRaw,
  },
  {
    path: 'BoneForge/Ipc/CustomizePlusIpc.cs',
    name: 'CustomizePlusIpc.cs',
    language: 'csharp',
    description: 'Read-only Dalamud IPC observer that displays what CustomizePlus reports for the target.',
    content: ipcRaw,
  },
  {
    path: 'BoneForge/Ipc/PenumbraGlamourerIpc.cs',
    name: 'PenumbraGlamourerIpc.cs',
    language: 'csharp',
    description: 'Penumbra/Glamourer NPC injector with native animation datapath preservation and Havok bone-name remapping.',
    content: penumbraGlamourerRaw,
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
    description: 'Main Model Viewer tab with embedded expansion-filtered NPC list, Body Mods & Human Swap, and Glamourer NPC Profiles.',
    content: mainWindowRaw,
  },
];
