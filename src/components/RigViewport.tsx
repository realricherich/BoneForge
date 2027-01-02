import {useCallback, useEffect, useMemo, useRef, useState} from 'react';
import {
  FolderUp,
  RotateCcw,
  Trash2,
  ZoomIn,
  ZoomOut,
} from 'lucide-react';
import JSZip from 'jszip';
import * as THREE from 'three';
import {OrbitControls} from 'three/examples/jsm/controls/OrbitControls.js';
import {RoomEnvironment} from 'three/examples/jsm/environments/RoomEnvironment.js';
import type {
  ActiveBodyModStatus,
  BodyModProportionId,
  BoneInjectionRule,
  BossNpcModel,
  ClothVisibility,
  GlamourerNpcProfile,
  ImportedModBundle,
  ImportedSkinTexture,
} from '../types/boneforge';
import {
  buildCatalogMdlPack,
  type GlamourerPreviewOverrides,
  parseGlamourerDesignForPreview,
} from '../three/catalogMdlPack';
import {
  applyRigDeformations,
  buildProteusRigScene,
  type BuiltRigScene,
  type ClothSlotKey,
  type ParsedFfxivMdl,
  parseFfxivMdlFile,
  resolveConnectedBonesAndParts,
  retargetImportedMdlsToBase,
  sampleTextureDominantRgb,
  updateRigWeightHeatmap,
} from '../three/mdlLoader';
import {decodeFfxivTexFile} from '../three/texDecoder';
import {
  extractPenumbraFileMapFromJson,
  extractTexPathsFromMtrlBytes,
  extractTtmp2Entries,
} from '../utils/modImporter';
import {InfoTooltip} from './InfoTooltip';

export interface ViewerConnectedInfo {
  boneName: string | null;
  childBones: string[];
  syncedChildBones: string[];
  connectedParts: {id: string; code: string; label: string; slotLabel: string}[];
}

interface RigViewportProps {
  boss: BossNpcModel;
  rules: BoneInjectionRule[];
  selectedBoneName: string | null;
  onSelectBone: (boneName: string) => void;
  bodyModId: BodyModProportionId;
  onChangeBodyMod: (modId: BodyModProportionId) => void;
  clothVisibility: ClothVisibility;
  onChangeClothVisibility: (next: ClothVisibility) => void;
  bodyModStatus?: ActiveBodyModStatus | null;
  externalSkinTex?: ImportedSkinTexture | null;
  externalModAssets?: ImportedModBundle | null;
  humanBaseCode?: string;
  activeGlamourerProfile?: GlamourerNpcProfile | null;
  hasInjectedBones?: boolean;
  compact?: boolean;
  onConnectedInfoChange?: (info: ViewerConnectedInfo) => void;
  focusSubmeshRequest?: {submeshId: string; nonce: number} | null;
}

type ModelRenderMode = 'pbr' | 'weights' | 'wireframe';

const BODY_MOD_OPTIONS: {id: BodyModProportionId; label: string}[] = [
  {id: 'native', label: 'Native / Vanilla'},
  {id: 'bibo_plus', label: 'Bibo+ (Curvy)'},
  {id: 'yas_skeleton', label: 'YAS (Sculpted)'},
  {id: 'ivcs2', label: 'IVCS2 (Anatomical)'},
  {id: 'tbse', label: 'TBSE (Athletic)'},
  {id: 'gen3', label: 'Gen3 (Playable)'},
];

const CAMERA_PRESETS = [
  {id: 'three_quarter', label: '3/4', dir: new THREE.Vector3(0.42, 0.08, 0.90)},
  {id: 'front', label: 'Front', dir: new THREE.Vector3(0, 0.04, 1)},
  {id: 'side', label: 'Side', dir: new THREE.Vector3(1, 0.04, 0.02)},
  {id: 'back', label: 'Back', dir: new THREE.Vector3(0, 0.06, -1)},
] as const;

const SLOT_GROUP_ORDER: Record<ClothSlotKey, number> = {
  body: 1,
  face: 2,
  hair: 3,
  head: 4,
  top: 5,
  gloves: 6,
  bottoms: 7,
  shoes: 8,
  accessories: 9,
};

const SLOT_SHORT_LABELS: Record<ClothSlotKey, string> = {
  body: 'Body',
  face: 'Face',
  hair: 'Hair',
  head: 'Head',
  top: 'Top',
  gloves: 'Gloves',
  bottoms: 'Bottoms',
  shoes: 'Shoes',
  accessories: 'Acc',
};

export function RigViewport({
  boss,
  rules,
  selectedBoneName,
  onSelectBone,
  bodyModId,
  onChangeBodyMod,
  clothVisibility,
  onChangeClothVisibility,
  bodyModStatus = null,
  externalSkinTex = null,
  externalModAssets = null,
  humanBaseCode,
  activeGlamourerProfile = null,
  hasInjectedBones = false,
  compact = false,
  onConnectedInfoChange,
  focusSubmeshRequest = null,
}: RigViewportProps) {
  const mountRef = useRef<HTMLDivElement | null>(null);
  const fileInputRef = useRef<HTMLInputElement | null>(null);
  const partRowRefs = useRef<Map<string, HTMLDivElement>>(new Map());

  const [renderMode, setRenderMode] = useState<ModelRenderMode>('pbr');
  const [showBones, setShowBones] = useState(false);
  const [selectedSubmeshId, setSelectedSubmeshId] = useState<string | null>(null);
  const [connectedSubmeshIds, setConnectedSubmeshIds] = useState<Set<string>>(() => new Set());
  const [hoveredPartLabel, setHoveredPartLabel] = useState<string | null>(null);
  const [contextLost, setContextLost] = useState(false);
  const [webglError, setWebglError] = useState<string | null>(null);
  const [webglRetryNonce, setWebglRetryNonce] = useState(0);
  const [isDraggingFiles, setIsDraggingFiles] = useState(false);

  const compactRef = useRef(compact);
  compactRef.current = compact;

  const [customMdls, setCustomMdls] = useState<ParsedFfxivMdl[]>([]);
  const [customTextures, setCustomTextures] = useState<Map<string, THREE.Texture>>(() => new Map());
  const [customMtrlHints, setCustomMtrlHints] = useState<Map<string, string[]>>(() => new Map());
  const [hiddenSubmeshIds, setHiddenSubmeshIds] = useState<Set<string>>(() => new Set());
  const [assetStatusNote, setAssetStatusNote] = useState<string | null>(null);

  const sceneStateRef = useRef<{
    renderer: THREE.WebGLRenderer;
    scene: THREE.Scene;
    camera: THREE.PerspectiveCamera;
    controls: OrbitControls;
    rig: BuiltRigScene | null;
    skeletonOverlayGroup: THREE.Group;
    jointMeshes: THREE.Mesh[];
    boneLineSegments: THREE.LineSegments | null;
    frameCenter: THREE.Vector3;
    frameRadius: number;
    requestRender: () => void;
    transitionTargetPos: THREE.Vector3 | null;
    transitionTargetLook: THREE.Vector3 | null;
    bonesDirty: boolean;
  } | null>(null);
  const heatmapActiveRef = useRef(false);
  const lastHoveredLabelRef = useRef<string | null>(null);

  const onSelectBoneRef = useRef(onSelectBone);
  onSelectBoneRef.current = onSelectBone;
  const onConnectedInfoChangeRef = useRef(onConnectedInfoChange);
  onConnectedInfoChangeRef.current = onConnectedInfoChange;
  const lastConnectedEmitKeyRef = useRef<string>('');
  const rulesRef = useRef(rules);
  rulesRef.current = rules;
  const showBonesRef = useRef(showBones);
  showBonesRef.current = showBones;

  const customTexturesRef = useRef(customTextures);
  customTexturesRef.current = customTextures;
  useEffect(() => {
    return () => {
      for (const tex of customTexturesRef.current.values()) {
        tex.dispose();
      }
    };
  }, []);

  const decodedExternalSkin = useMemo(() => {
    if (!externalSkinTex) return null;
    try {
      const copy = new Uint8Array(externalSkinTex.bytes.length);
      copy.set(externalSkinTex.bytes);
      return decodeFfxivTexFile(copy.buffer).texture;
    } catch {
      return null;
    }
  }, [externalSkinTex]);

  useEffect(() => {
    return () => {
      decodedExternalSkin?.dispose();
    };
  }, [decodedExternalSkin]);

  const decodedExternalBundle = useMemo(() => {
    const mdls: ParsedFfxivMdl[] = [];
    const textures = new Map<string, THREE.Texture>();
    const mtrlHints = new Map<string, string[]>();
    if (!externalModAssets) return {mdls, textures, mtrlHints};

    for (const mdlAsset of externalModAssets.mdls) {
      try {
        const copy = new Uint8Array(mdlAsset.bytes.length);
        copy.set(mdlAsset.bytes);
        const label = mdlAsset.gamePath || mdlAsset.fileName;
        const parsed = parseFfxivMdlFile(copy.buffer, label);
        if (parsed.submeshes.length > 0) mdls.push(parsed);
      } catch {
        // Skip invalid or metadata-only .mdl entry cleanly
      }
    }

    for (const mtrl of externalModAssets.mtrls) {
      const fLow = mtrl.fileName.toLowerCase().replace(/^\/+/, '');
      const fBase = fLow.replace(/^.*\//, '');
      mtrlHints.set(fLow, mtrl.texPaths);
      mtrlHints.set(fBase, mtrl.texPaths);
      if (mtrl.gamePath) {
        const gLow = mtrl.gamePath.toLowerCase().replace(/^\/+/, '');
        mtrlHints.set(gLow, mtrl.texPaths);
        mtrlHints.set(gLow.replace(/^.*\//, ''), mtrl.texPaths);
      }
    }

    for (const texAsset of externalModAssets.textures) {
      if (!texAsset.name.toLowerCase().endsWith('.tex')) continue;
      try {
        const copy = new Uint8Array(texAsset.bytes.length);
        copy.set(texAsset.bytes);
        const decoded = decodeFfxivTexFile(copy.buffer).texture;
        textures.set(texAsset.name, decoded);
      } catch {
        // Skip unsupported compressed sub-variants cleanly
      }
    }

    return {mdls, textures, mtrlHints};
  }, [externalModAssets]);

  useEffect(() => {
    return () => {
      for (const tex of decodedExternalBundle.textures.values()) {
        tex.dispose();
      }
    };
  }, [decodedExternalBundle]);

  const [externalRasterTextures, setExternalRasterTextures] = useState<Map<string, THREE.Texture>>(
    () => new Map(),
  );

  useEffect(() => {
    let cancelled = false;
    const created: THREE.Texture[] = [];
    const rasterAssets = (externalModAssets?.textures ?? []).filter((t) => {
      const l = t.name.toLowerCase();
      return l.endsWith('.png') || l.endsWith('.jpg') || l.endsWith('.jpeg') || l.endsWith('.webp');
    });

    if (rasterAssets.length === 0) {
      setExternalRasterTextures((prev) => (prev.size === 0 ? prev : new Map()));
      return;
    }

    const loader = new THREE.TextureLoader();
    void (async () => {
      const next = new Map<string, THREE.Texture>();
      for (const asset of rasterAssets) {
        if (cancelled) break;
        const lower = asset.name.toLowerCase();
        const mime = lower.endsWith('.png')
          ? 'image/png'
          : lower.endsWith('.webp')
            ? 'image/webp'
            : 'image/jpeg';
        const copy = new Uint8Array(asset.bytes.length);
        copy.set(asset.bytes);
        const url = URL.createObjectURL(new Blob([copy], {type: mime}));
        try {
          const tex = await loader.loadAsync(url);
          if (cancelled) {
            tex.dispose();
            break;
          }
          tex.colorSpace = THREE.SRGBColorSpace;
          tex.flipY = true;
          tex.wrapS = THREE.RepeatWrapping;
          tex.wrapT = THREE.RepeatWrapping;
          tex.needsUpdate = true;
          created.push(tex);
          next.set(asset.name, tex);
        } catch {
          // Ignore malformed raster image entry
        } finally {
          URL.revokeObjectURL(url);
        }
      }
      if (!cancelled) {
        setExternalRasterTextures(next);
      }
    })();

    return () => {
      cancelled = true;
      for (const t of created) t.dispose();
    };
  }, [externalModAssets]);

  const [glamourerOverrides, setGlamourerOverrides] = useState<GlamourerPreviewOverrides | null>(null);

  useEffect(() => {
    let cancelled = false;
    if (!activeGlamourerProfile) {
      setGlamourerOverrides(null);
      return;
    }
    void parseGlamourerDesignForPreview(activeGlamourerProfile).then((ov) => {
      if (!cancelled) setGlamourerOverrides(ov);
    });
    return () => {
      cancelled = true;
    };
  }, [activeGlamourerProfile]);

  const forceSmallclothes =
    bodyModId !== 'native' ||
    Boolean(bodyModStatus?.overwroteSkinAndSections) ||
    Boolean(hasInjectedBones);

  const effectiveHumanBase = humanBaseCode || bodyModStatus?.humanBaseCode;
  const catalogPack = useMemo(
    () =>
      buildCatalogMdlPack(boss, bodyModId, effectiveHumanBase, {
        forceSmallclothes,
        glamourerOverrides,
      }),
    [boss, bodyModId, effectiveHumanBase, forceSmallclothes, glamourerOverrides],
  );

  const activeSourceMdls = useMemo(() => {
    const ensureUniqueSubmeshIds = (mdls: typeof catalogPack.mdls) => {
      const seenIds = new Set<string>();
      let changed = false;
      const normalized = mdls.map((mdl) => {
        let mdlChanged = false;
        const nextSubs = mdl.submeshes.map((sub) => {
          if (!seenIds.has(sub.id)) {
            seenIds.add(sub.id);
            return sub;
          }
          mdlChanged = true;
          changed = true;
          let suffix = 2;
          let candidate = `${sub.id}~${suffix}`;
          while (seenIds.has(candidate)) {
            suffix += 1;
            candidate = `${sub.id}~${suffix}`;
          }
          seenIds.add(candidate);
          return {...sub, id: candidate};
        });
        return mdlChanged ? {...mdl, submeshes: nextSubs} : mdl;
      });
      return changed ? normalized : mdls;
    };

    const rawImported = customMdls.length > 0 ? customMdls : decodedExternalBundle.mdls;
    if (rawImported.length === 0) return ensureUniqueSubmeshIds(catalogPack.mdls);

    const retargeted = retargetImportedMdlsToBase(catalogPack.mdls, rawImported);
    const importedSlots = new Set(retargeted.flatMap((m) => m.submeshes.map((s) => s.clothSlot)));

    // Keep base face, hair, headgear, accessories, and non-replaced clothing slots so partial/body mods proportion cohesively onto the character
    const preservedBaseMdls = catalogPack.mdls
      .map((mdl) => ({
        ...mdl,
        submeshes: mdl.submeshes.filter((s) => !importedSlots.has(s.clothSlot)),
      }))
      .filter((mdl) => mdl.submeshes.length > 0);

    return ensureUniqueSubmeshIds([...preservedBaseMdls, ...retargeted]);
  }, [customMdls, decodedExternalBundle.mdls, catalogPack.mdls]);

  const activeMtrlHints = useMemo(() => {
    const merged = new Map<string, string[]>(decodedExternalBundle.mtrlHints);
    for (const [k, v] of customMtrlHints.entries()) merged.set(k, v);
    return merged;
  }, [decodedExternalBundle.mtrlHints, customMtrlHints]);

  const activeTextures = useMemo(() => {
    const merged = new Map<string, THREE.Texture>(catalogPack.textures);
    for (const [k, v] of decodedExternalBundle.textures.entries()) merged.set(k, v);
    for (const [k, v] of externalRasterTextures.entries()) merged.set(k, v);
    for (const [k, v] of customTextures.entries()) merged.set(k, v);
    if (decodedExternalSkin) {
      merged.set('override::body', decodedExternalSkin);
    }
    return merged;
  }, [catalogPack.textures, decodedExternalBundle.textures, externalRasterTextures, customTextures, decodedExternalSkin]);

  const ruleStructureKey = useMemo(
    () => rules.map((r) => `${r.boneName}:${r.enabled ? 1 : 0}`).join(','),
    [rules],
  );

  const activeRenderMdls = activeSourceMdls;

  useEffect(() => {
    setHiddenSubmeshIds(new Set());
    setSelectedSubmeshId(null);
  }, [boss.id]);

  // Build ordered Proteus-style numbered parts list (1.1, 1.2, 2.1, ...)
  const partListItems = useMemo(() => {
    const raw = activeRenderMdls.flatMap((m) => m.submeshes);
    const texEntries = Array.from(activeTextures.entries());
    const isUtil = (n: string) => /_(n|m|s|id|mask|normal|multi)\b|_n\.tex|_m\.tex|_s\.tex/i.test(n);
    const isOv = (n: string) => n.toLowerCase().startsWith('override::');
    const isProc = (n: string) => /^mt_[^/\\]+\.mtrl$/i.test(n.trim());
    const isImp = (n: string) => !isOv(n) && !isProc(n);

    const findTexRgb = (materialName: string, subName: string, slot: ClothSlotKey): [number, number, number] => {
      const matNorm = materialName.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
      const matBase = matNorm.replace(/^.*\//, '');
      const hintPaths =
        activeMtrlHints.get(matNorm) ??
        activeMtrlHints.get(matBase) ??
        activeMtrlHints.get(matBase.replace(/\.mtrl$/, ''));
      if (hintPaths) {
        for (const h of hintPaths) {
          if (isUtil(h)) continue;
          const hNorm = h.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
          const hBase = hNorm.replace(/^.*\//, '');
          for (const [k, tex] of texEntries) {
            if (!isImp(k)) continue;
            const tLow = k.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
            if (tLow === hNorm || tLow.endsWith(`/${hBase}`) || tLow === hBase) {
              return sampleTextureDominantRgb(tex);
            }
          }
        }
      }
      const mLower = matBase.replace(/^mt_/, '').replace(/\.mtrl$/, '').replace(/_[a-z]$/, '');
      const sLower = subName.toLowerCase();
      for (const [k, tex] of texEntries) {
        if (!isImp(k)) continue;
        const tLower = k.toLowerCase();
        if (isUtil(tLower)) continue;
        if ((mLower && mLower.length >= 3 && tLower.includes(mLower)) || (sLower && sLower.length >= 3 && tLower.includes(sLower))) {
          return sampleTextureDominantRgb(tex);
        }
      }
      for (const [k, tex] of texEntries) {
        if (k.toLowerCase() === `override::${slot}`) {
          return sampleTextureDominantRgb(tex);
        }
      }
      for (const [k, tex] of texEntries) {
        if (!isProc(k)) continue;
        const tLower = k.toLowerCase();
        if (tLower === matNorm || tLower === matBase) {
          return sampleTextureDominantRgb(tex);
        }
      }
      return [148, 163, 184];
    };

    const sorted = [...raw].sort((a, b) => {
      const ga = SLOT_GROUP_ORDER[a.clothSlot] ?? 99;
      const gb = SLOT_GROUP_ORDER[b.clothSlot] ?? 99;
      if (ga !== gb) return ga - gb;
      return a.meshIndex - b.meshIndex;
    });

    const groupIndexBySlot = new Map<ClothSlotKey, number>();
    const itemCountInGroup = new Map<number, number>();
    let nextGroup = 1;

    return sorted.map((sub) => {
      let gNum = groupIndexBySlot.get(sub.clothSlot);
      if (gNum === undefined) {
        gNum = nextGroup++;
        groupIndexBySlot.set(sub.clothSlot, gNum);
      }
      const subNum = (itemCountInGroup.get(gNum) ?? 0) + 1;
      itemCountInGroup.set(gNum, subNum);

      return {
        sub,
        code: `${gNum}.${subNum}`,
        label: sub.name,
        slotLabel: SLOT_SHORT_LABELS[sub.clothSlot] ?? sub.clothSlot,
        rgb: findTexRgb(sub.materialName, sub.name, sub.clothSlot),
      };
    });
  }, [activeRenderMdls, activeTextures, activeMtrlHints]);

  const partListItemsRef = useRef(partListItems);
  partListItemsRef.current = partListItems;

  const anatomyPartItems = useMemo(
    () =>
      partListItems.filter(
        (p) => p.sub.clothSlot === 'body' || p.sub.clothSlot === 'face' || p.sub.clothSlot === 'hair',
      ),
    [partListItems],
  );
  const clothPartItems = useMemo(
    () =>
      partListItems.filter(
        (p) => p.sub.clothSlot !== 'body' && p.sub.clothSlot !== 'face' && p.sub.clothSlot !== 'hair',
      ),
    [partListItems],
  );

  const handleSelectPartFromCanvas = useCallback((submeshId: string) => {
    setSelectedSubmeshId(submeshId);
    const rowEl = partRowRefs.current.get(submeshId);
    rowEl?.scrollIntoView({block: 'nearest', behavior: 'smooth'});
  }, []);

  const handleSelectPartFromCanvasRef = useRef(handleSelectPartFromCanvas);
  handleSelectPartFromCanvasRef.current = handleSelectPartFromCanvas;

  useEffect(() => {
    if (!focusSubmeshRequest) return;
    handleSelectPartFromCanvas(focusSubmeshRequest.submeshId);
  }, [focusSubmeshRequest, handleSelectPartFromCanvas]);

  // 1. Initialize WebGLRenderer + Proteus Studio Scene
  useEffect(() => {
    const container = mountRef.current;
    if (!container) return;

    const glProbe = (() => {
      try {
        const probeCanvas = document.createElement('canvas');
        const probe =
          (probeCanvas.getContext('webgl2', {
            failIfMajorPerformanceCaveat: false,
          }) as WebGL2RenderingContext | null) ??
          (probeCanvas.getContext('webgl', {
            failIfMajorPerformanceCaveat: false,
          }) as WebGLRenderingContext | null);
        if (!probe) {
          return {supported: false, isSoftwareGl: true};
        }
        const ext = probe.getExtension('WEBGL_debug_renderer_info');
        const param = ext ? ext.UNMASKED_RENDERER_WEBGL : probe.RENDERER;
        const gpu = String(probe.getParameter(param) ?? '');
        probe.getExtension('WEBGL_lose_context')?.loseContext();
        return {
          supported: true,
          isSoftwareGl: /SwiftShader|llvmpipe|softpipe|Software|Basic Render/i.test(gpu),
        };
      } catch {
        return {supported: false, isSoftwareGl: true};
      }
    })();

    if (!glProbe.supported) {
      setWebglError('WebGL context could not be initialized in this browser environment.');
      return;
    }

    const isSoftwareGl = glProbe.isSoftwareGl;
    const width = Math.max(container.clientWidth, 260);
    const height = Math.max(container.clientHeight, compactRef.current ? 360 : 480);

    let renderer: THREE.WebGLRenderer | null = null;
    try {
      renderer = new THREE.WebGLRenderer({
        antialias: !isSoftwareGl,
        powerPreference: isSoftwareGl ? 'default' : 'high-performance',
        failIfMajorPerformanceCaveat: false,
      });
    } catch {
      try {
        renderer = new THREE.WebGLRenderer({
          antialias: false,
          powerPreference: 'default',
          failIfMajorPerformanceCaveat: false,
        });
      } catch (err) {
        const message =
          err instanceof Error && err.message
            ? err.message
            : 'WebGL context could not be initialized.';
        setWebglError(message);
        return;
      }
    }

    setWebglError(null);
    renderer.outputColorSpace = THREE.SRGBColorSpace;
    renderer.toneMapping = THREE.ACESFilmicToneMapping;
    renderer.toneMappingExposure = 1.08;
    renderer.setPixelRatio(isSoftwareGl ? 1 : Math.min(window.devicePixelRatio, 2));
    renderer.setSize(width, height, false);
    renderer.shadowMap.enabled = !isSoftwareGl;
    renderer.shadowMap.type = THREE.PCFSoftShadowMap;
    renderer.domElement.style.display = 'block';
    renderer.domElement.style.width = '100%';
    renderer.domElement.style.height = '100%';
    container.innerHTML = '';
    container.appendChild(renderer.domElement);

    const onContextLost = (e: Event) => {
      e.preventDefault();
      setContextLost(true);
    };
    const onContextRestored = () => {
      setContextLost(false);
    };
    renderer.domElement.addEventListener('webglcontextlost', onContextLost);
    renderer.domElement.addEventListener('webglcontextrestored', onContextRestored);

    const scene = new THREE.Scene();
    scene.background = new THREE.Color('#131926');
    scene.fog = new THREE.Fog('#131926', 6.5, 16.0);

    try {
      const pmremGenerator = new THREE.PMREMGenerator(renderer);
      scene.environment = pmremGenerator.fromScene(new RoomEnvironment(), 0.04).texture;
      pmremGenerator.dispose();
    } catch {
      // Continue with direct 3-point studio lighting if PMREM setup is unsupported
    }

    const defaultCenter = new THREE.Vector3(0, 0.94, 0);
    const camera = new THREE.PerspectiveCamera(36, width / height, 0.05, 60);
    camera.position.set(1.05, 1.12, 2.35);

    const controls = new OrbitControls(camera, renderer.domElement);
    controls.target.copy(defaultCenter);
    controls.enablePan = true;
    controls.screenSpacePanning = true;
    controls.enableDamping = !isSoftwareGl;
    controls.dampingFactor = 0.08;
    controls.minDistance = 0.35;
    controls.maxDistance = 12.0;
    controls.maxPolarAngle = Math.PI * 0.85;
    controls.update();

    // 3-Point Studio Lighting Rig
    const hemiLight = new THREE.HemisphereLight('#C8DCFF', '#1F2736', 0.92);
    scene.add(hemiLight);

    const keyLight = new THREE.DirectionalLight('#FFF3E6', 1.95);
    keyLight.position.set(2.4, 3.6, 2.8);
    keyLight.castShadow = !isSoftwareGl;
    keyLight.shadow.mapSize.set(1024, 1024);
    keyLight.shadow.camera.near = 0.3;
    keyLight.shadow.camera.far = 12;
    keyLight.shadow.bias = -0.0004;
    keyLight.shadow.normalBias = 0.02;
    scene.add(keyLight);

    const fillLight = new THREE.DirectionalLight('#93BAFF', 0.85);
    fillLight.position.set(-2.5, 1.8, 1.8);
    scene.add(fillLight);

    const rimLight = new THREE.DirectionalLight('#84D8FF', 1.1);
    rimLight.position.set(0.2, 2.4, -2.6);
    scene.add(rimLight);

    const floorGeom = new THREE.CircleGeometry(2.8, 64);
    floorGeom.rotateX(-Math.PI / 2);
    const floorMat = new THREE.MeshStandardMaterial({
      color: '#101622',
      roughness: 0.9,
      metalness: 0.06,
    });
    const floorMesh = new THREE.Mesh(floorGeom, floorMat);
    floorMesh.receiveShadow = true;
    scene.add(floorMesh);

    const skeletonOverlayGroup = new THREE.Group();
    scene.add(skeletonOverlayGroup);

    let frameId = 0;
    let renderBusy = false;
    let renderDirty = false;
    let disposed = false;
    const clock = new THREE.Clock();

    const afterDraw = (cb: () => void) => {
      const gl = renderer.getContext() as WebGL2RenderingContext | null;
      const sync = gl?.fenceSync ? gl.fenceSync(gl.SYNC_GPU_COMMANDS_COMPLETE, 0) : null;
      if (!gl || !sync) {
        frameId = window.setTimeout(cb, 80);
        return;
      }
      gl.flush();
      const poll = () => {
        if (disposed) {
          gl.deleteSync(sync);
          return;
        }
        const st = gl.getSyncParameter(sync, gl.SYNC_STATUS);
        if (st === gl.UNSIGNALED) {
          frameId = window.setTimeout(poll, 5);
        } else {
          gl.deleteSync(sync);
          frameId = window.setTimeout(cb, 80);
        }
      };
      frameId = window.setTimeout(poll, 5);
    };

    const requestRender = () => {
      if (disposed) return;
      if (renderBusy) {
        renderDirty = true;
        return;
      }
      renderBusy = true;
      frameId = requestAnimationFrame(() => {
        if (disposed) return;
        renderDirty = false;
        const delta = Math.min(clock.getDelta(), 0.08);
        const state = sceneStateRef.current;

        let animating = false;
        if (state?.transitionTargetPos && state?.transitionTargetLook) {
          const factor = 1 - Math.exp(-9 * delta);
          camera.position.lerp(state.transitionTargetPos, factor);
          controls.target.lerp(state.transitionTargetLook, factor);
          if (
            camera.position.distanceTo(state.transitionTargetPos) < 0.006 &&
            controls.target.distanceTo(state.transitionTargetLook) < 0.006
          ) {
            camera.position.copy(state.transitionTargetPos);
            controls.target.copy(state.transitionTargetLook);
            state.transitionTargetPos = null;
            state.transitionTargetLook = null;
          } else {
            animating = true;
          }
        }

        const moved = controls.update();
        if (moved && controls.enableDamping) animating = true;

        if (state?.rig && showBonesRef.current && state.bonesDirty) {
          updateSkeletonOverlayPositions(state);
          state.bonesDirty = false;
        }

        renderer.render(scene, camera);

        const done = () => {
          renderBusy = false;
          if (renderDirty || animating) requestRender();
        };
        if (isSoftwareGl) afterDraw(done);
        else done();
      });
    };

    controls.addEventListener('start', () => {
      if (sceneStateRef.current) {
        sceneStateRef.current.transitionTargetPos = null;
        sceneStateRef.current.transitionTargetLook = null;
      }
    });
    controls.addEventListener('change', requestRender);

    // Raycast bone picking (layer 1) AND direct 3D mesh piece picking (layer 0)
    const boneRaycaster = new THREE.Raycaster();
    boneRaycaster.layers.set(1);
    const meshRaycaster = new THREE.Raycaster();
    meshRaycaster.layers.set(0);
    const pointerNdc = new THREE.Vector2();
    let pointerDownPos = {x: 0, y: 0};

    const onPointerDown = (e: PointerEvent) => {
      pointerDownPos = {x: e.clientX, y: e.clientY};
    };

    let lastHoverRaycastAt = 0;

    const updateHoverLabel = (next: string | null) => {
      if (lastHoveredLabelRef.current !== next) {
        lastHoveredLabelRef.current = next;
        setHoveredPartLabel(next);
      }
    };

    const onPointerMove = (e: PointerEvent) => {
      if (e.buttons !== 0) return; // Skip expensive CPU raycasting while orbiting or panning
      const now = performance.now();
      if (now - lastHoverRaycastAt < 45) return;
      lastHoverRaycastAt = now;

      const state = sceneStateRef.current;
      if (!state) return;
      const rect = renderer.domElement.getBoundingClientRect();
      pointerNdc.x = ((e.clientX - rect.left) / rect.width) * 2 - 1;
      pointerNdc.y = -((e.clientY - rect.top) / rect.height) * 2 + 1;

      if (showBonesRef.current && state.jointMeshes.length > 0) {
        boneRaycaster.setFromCamera(pointerNdc, camera);
        const boneHits = boneRaycaster.intersectObjects(state.jointMeshes, false);
        if (boneHits.length > 0) {
          updateHoverLabel(`Bone: ${boneHits[0].object.userData.boneName as string}`);
          renderer.domElement.style.cursor = 'pointer';
          return;
        }
      }

      if (state.rig && state.rig.loadedMdlMeshes.length > 0) {
        meshRaycaster.setFromCamera(pointerNdc, camera);
        const visibleMeshes = state.rig.loadedMdlMeshes
          .filter((item) => item.mesh.visible)
          .map((item) => item.mesh);
        const hits = meshRaycaster.intersectObjects(visibleMeshes, false);
        if (hits.length > 0) {
          updateHoverLabel(hits[0].object.name || 'Model Part');
          renderer.domElement.style.cursor = 'pointer';
          return;
        }
      }

      updateHoverLabel(null);
      renderer.domElement.style.cursor = 'grab';
    };

    const onPointerUp = (e: PointerEvent) => {
      const dist = Math.hypot(e.clientX - pointerDownPos.x, e.clientY - pointerDownPos.y);
      if (dist > 5) return;
      const state = sceneStateRef.current;
      if (!state) return;

      const rect = renderer.domElement.getBoundingClientRect();
      pointerNdc.x = ((e.clientX - rect.left) / rect.width) * 2 - 1;
      pointerNdc.y = -((e.clientY - rect.top) / rect.height) * 2 + 1;

      if (showBonesRef.current && state.jointMeshes.length > 0) {
        boneRaycaster.setFromCamera(pointerNdc, camera);
        const boneHits = boneRaycaster.intersectObjects(state.jointMeshes, false);
        if (boneHits.length > 0) {
          const boneName = boneHits[0].object.userData.boneName as string;
          if (boneName) onSelectBoneRef.current(boneName);
          return;
        }
      }

      if (state.rig && state.rig.loadedMdlMeshes.length > 0) {
        meshRaycaster.setFromCamera(pointerNdc, camera);
        const visibleMeshes = state.rig.loadedMdlMeshes
          .filter((item) => item.mesh.visible)
          .map((item) => item.mesh);
        const hits = meshRaycaster.intersectObjects(visibleMeshes, false);
        if (hits.length > 0) {
          const submeshId = hits[0].object.userData.submeshId as string | undefined;
          if (submeshId) {
            handleSelectPartFromCanvasRef.current(submeshId);
          }
        }
      }
    };

    renderer.domElement.addEventListener('pointerdown', onPointerDown);
    renderer.domElement.addEventListener('pointermove', onPointerMove);
    renderer.domElement.addEventListener('pointerup', onPointerUp);

    let resizeRafId = 0;
    let lastResizeW = width;
    let lastResizeH = height;
    const ro = new ResizeObserver(() => {
      if (disposed) return;
      cancelAnimationFrame(resizeRafId);
      resizeRafId = requestAnimationFrame(() => {
        if (disposed) return;
        const cw = Math.round(container.clientWidth);
        const ch = Math.round(container.clientHeight);
        if (cw <= 0 || ch <= 0) return;
        if (cw === lastResizeW && ch === lastResizeH) return;
        lastResizeW = cw;
        lastResizeH = ch;
        camera.aspect = cw / ch;
        camera.updateProjectionMatrix();
        renderer.setSize(cw, ch, false);
        requestRender();
      });
    });
    ro.observe(container);

    sceneStateRef.current = {
      renderer,
      scene,
      camera,
      controls,
      rig: null,
      skeletonOverlayGroup,
      jointMeshes: [],
      boneLineSegments: null,
      frameCenter: defaultCenter.clone(),
      frameRadius: 1.0,
      requestRender,
      transitionTargetPos: null,
      transitionTargetLook: null,
      bonesDirty: true,
    };

    requestRender();

    return () => {
      disposed = true;
      cancelAnimationFrame(frameId);
      cancelAnimationFrame(resizeRafId);
      clearTimeout(frameId);
      ro.disconnect();
      renderer.domElement.removeEventListener('webglcontextlost', onContextLost);
      renderer.domElement.removeEventListener('webglcontextrestored', onContextRestored);
      renderer.domElement.removeEventListener('pointerdown', onPointerDown);
      renderer.domElement.removeEventListener('pointermove', onPointerMove);
      renderer.domElement.removeEventListener('pointerup', onPointerUp);
      controls.dispose();
      floorGeom.dispose();
      floorMat.dispose();
      if (scene.environment) {
        scene.environment.dispose();
        scene.environment = null;
      }
      if (sceneStateRef.current) {
        clearSkeletonOverlay(sceneStateRef.current);
        if (sceneStateRef.current.rig) {
          sceneStateRef.current.rig.dispose();
        }
      }
      renderer.dispose();
      sceneStateRef.current = null;
    };
  }, [webglRetryNonce]);

  // 2. Rebuild Rig & Auto-Pieced Meshes when Model, Body Mod, Glamourer Profile, or Imported Assets Change
  const rigRebuildKey = useMemo(
    () =>
      `${boss.id}:${effectiveHumanBase ?? ''}:${ruleStructureKey}:${bodyModId}:${forceSmallclothes ? 1 : 0}:${glamourerOverrides?.signature ?? ''}:${externalSkinTex?.name ?? ''}:${decodedExternalBundle.mdls.map((m) => m.fileName).join('|')}:${Array.from(decodedExternalBundle.textures.keys()).join('|')}:${Array.from(externalRasterTextures.keys()).join('|')}:${customMdls.map((m) => m.fileName).join('|')}:${Array.from(customTextures.keys()).join('|')}:${activeMtrlHints.size}`,
    [
      boss.id,
      effectiveHumanBase,
      ruleStructureKey,
      bodyModId,
      forceSmallclothes,
      glamourerOverrides,
      externalSkinTex?.name,
      decodedExternalBundle,
      externalRasterTextures,
      customMdls,
      customTextures,
      activeMtrlHints.size,
    ],
  );

  const prevBossIdRef = useRef<string>(boss.id);

  useEffect(() => {
    const state = sceneStateRef.current;
    if (!state) return;

    if (state.rig) {
      state.scene.remove(state.rig.group);
      state.rig.dispose();
      state.rig = null;
    }
    clearSkeletonOverlay(state);

    const rig = buildProteusRigScene(
      boss,
      rulesRef.current,
      activeRenderMdls,
      activeTextures,
      {mtrlTexHints: activeMtrlHints},
    );
    state.scene.add(rig.group);
    state.rig = rig;

    if (prevBossIdRef.current !== boss.id || customMdls.length > 0) {
      prevBossIdRef.current = boss.id;
      const box = new THREE.Box3();
      for (const m of activeRenderMdls) {
        const min = m.boundsCenter.clone().addScalar(-m.boundsRadius);
        const max = m.boundsCenter.clone().addScalar(m.boundsRadius);
        box.expandByPoint(min);
        box.expandByPoint(max);
      }
      if (!box.isEmpty()) {
        const center = new THREE.Vector3();
        const size = new THREE.Vector3();
        box.getCenter(center);
        box.getSize(size);
        state.frameCenter.copy(center);
        state.frameRadius = Math.max(0.55, size.length() * 0.5);

        const dist = Math.max(1.35, state.frameRadius * 2.45);
        const dir = CAMERA_PRESETS[0].dir.clone().normalize();
        state.transitionTargetLook = state.frameCenter.clone();
        state.transitionTargetPos = state.frameCenter.clone().addScaledVector(dir, dist);
      }
    }

    buildSkeletonOverlay(state, rig);
    state.bonesDirty = true;
    state.requestRender();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [rigRebuildKey]);

  // 3. Apply Live Bone Deformations, Connected Part/Chain Highlight, Cloth Visibility & Heatmap
  useEffect(() => {
    const state = sceneStateRef.current;
    if (!state || !state.rig) return;

    applyRigDeformations(state.rig, rules, bodyModId, clothVisibility, hiddenSubmeshIds);

    for (const pr of state.rig.proportionRings) {
      pr.ring.visible = false;
    }

    const resolved = resolveConnectedBonesAndParts(state.rig, rules, selectedBoneName);
    const connectedPartSet = new Set(resolved.connectedSubmeshIds);
    const syncedBoneLowSet = new Set(resolved.syncedChildBones.map((n) => n.toLowerCase()));
    const selBoneLow = selectedBoneName?.toLowerCase() ?? null;

    const emitKey = `${resolved.boneName ?? ''}|${resolved.childBones.join(',')}|${resolved.syncedChildBones.join(',')}|${resolved.connectedSubmeshIds.join(',')}`;
    if (lastConnectedEmitKeyRef.current !== emitKey) {
      lastConnectedEmitKeyRef.current = emitKey;
      setConnectedSubmeshIds(connectedPartSet);
      const itemById = new Map(partListItemsRef.current.map((it) => [it.sub.id, it]));
      onConnectedInfoChangeRef.current?.({
        boneName: resolved.boneName,
        childBones: resolved.childBones,
        syncedChildBones: resolved.syncedChildBones,
        connectedParts: resolved.connectedSubmeshIds.map((id) => {
          const it = itemById.get(id);
          return {
            id,
            code: it?.code ?? '-',
            label: it?.label ?? id,
            slotLabel: it?.slotLabel ?? 'Part',
          };
        }),
      });
    }

    const nextWireframe = renderMode === 'wireframe';
    for (const item of state.rig.loadedMdlMeshes) {
      const isSelectedPart =
        !!selectedSubmeshId && item.submeshId === selectedSubmeshId && renderMode === 'pbr';
      const isConnectedPart =
        !isSelectedPart && connectedPartSet.has(item.submeshId) && renderMode === 'pbr';
      if (item.material.wireframe !== nextWireframe) {
        item.material.wireframe = nextWireframe;
        item.material.needsUpdate = true;
      }
      item.material.emissive.setHex(
        isSelectedPart ? 0x2563eb : isConnectedPart ? 0xd97706 : 0x000000,
      );
      item.material.emissiveIntensity = isSelectedPart ? 0.28 : isConnectedPart ? 0.24 : 0;
    }
    const wantWeights = renderMode === 'weights';
    if (wantWeights || heatmapActiveRef.current) {
      updateRigWeightHeatmap(state.rig, selectedBoneName, wantWeights, rules);
      heatmapActiveRef.current = wantWeights;
    }

    state.skeletonOverlayGroup.visible = showBones;
    const ruleSet = new Set(rules.map((r) => r.boneName.toLowerCase()));
    const nativeSet = new Set(boss.nativeBones.map((b) => b.name.toLowerCase()));

    for (const jm of state.jointMeshes) {
      const bName = (jm.userData.boneName as string) ?? '';
      const lower = bName.toLowerCase();
      const isInjected = !nativeSet.has(lower) || ruleSet.has(lower);
      jm.visible = true;

      const isSelected = !!selBoneLow && lower === selBoneLow;
      const isSyncedChild = !isSelected && syncedBoneLowSet.has(lower);
      const mat = jm.material as THREE.MeshBasicMaterial;
      if (isSelected) {
        mat.color.set('#FBBF24');
        jm.scale.setScalar(1.55);
      } else if (isSyncedChild) {
        mat.color.set('#FB923C');
        jm.scale.setScalar(1.28);
      } else if (isInjected) {
        mat.color.set('#38BDF8');
        jm.scale.setScalar(1.05);
      } else {
        mat.color.set('#94A3B8');
        jm.scale.setScalar(0.78);
      }
    }

    // Highlight active & synced parent-child chain lines in warm gold-amber
    if (state.boneLineSegments) {
      const pairs = state.boneLineSegments.userData.pairs as [THREE.Bone, THREE.Bone][] | undefined;
      const colorAttr = state.boneLineSegments.geometry.attributes.color as
        | THREE.BufferAttribute
        | undefined;
      if (pairs && colorAttr) {
        for (let i = 0; i < pairs.length; i++) {
          const pLow = pairs[i][0].name.toLowerCase();
          const cLow = pairs[i][1].name.toLowerCase();
          const activeChain =
            !!selBoneLow &&
            ((pLow === selBoneLow || syncedBoneLowSet.has(pLow)) &&
              (cLow === selBoneLow || syncedBoneLowSet.has(cLow)));
          const rC = activeChain ? 0.98 : 0.36;
          const gC = activeChain ? 0.75 : 0.62;
          const bC = activeChain ? 0.14 : 0.96;
          colorAttr.setXYZ(i * 2, rC, gC, bC);
          colorAttr.setXYZ(i * 2 + 1, rC, gC, bC);
        }
        colorAttr.needsUpdate = true;
      }
    }

    state.bonesDirty = true;
    state.requestRender();
  }, [
    boss,
    rules,
    bodyModId,
    clothVisibility,
    hiddenSubmeshIds,
    selectedSubmeshId,
    renderMode,
    selectedBoneName,
    showBones,
    rigRebuildKey,
  ]);

  const handleFilesSelected = useCallback(async (files: FileList | File[]) => {
    const fileArray = Array.from(files);
    if (fileArray.length === 0) return;

    const newMdls: ParsedFfxivMdl[] = [];
    const newTexEntries: [string, THREE.Texture][] = [];
    const newMtrlHints = new Map<string, string[]>();
    const warnings: string[] = [];
    const texLoader = new THREE.TextureLoader();

    const loadImageBlob = async (blob: Blob, labels: string[]) => {
      const url = URL.createObjectURL(blob);
      try {
        const tex = await texLoader.loadAsync(url);
        tex.colorSpace = THREE.SRGBColorSpace;
        tex.flipY = true;
        tex.wrapS = THREE.RepeatWrapping;
        tex.wrapT = THREE.RepeatWrapping;
        tex.needsUpdate = true;
        for (const label of labels) {
          newTexEntries.push([label, tex]);
        }
      } catch {
        warnings.push(`${labels[0] ?? 'image'}: failed to decode image`);
      } finally {
        URL.revokeObjectURL(url);
      }
    };

    const ingestBuffer = async (buf: ArrayBuffer, name: string, extraGamePaths: string[] = []) => {
      const lower = name.toLowerCase();
      const primaryName = extraGamePaths[0] ?? name;
      if (lower.endsWith('.mdl')) {
        try {
          const parsed = parseFfxivMdlFile(buf, primaryName);
          if (parsed.submeshes.length === 0) {
            warnings.push(`${name}: no LOD0 meshes parsed`);
          } else {
            newMdls.push(parsed);
          }
        } catch (err) {
          warnings.push(`${name}: ${(err as Error).message}`);
        }
      } else if (lower.endsWith('.mtrl')) {
        const texPaths = extractTexPathsFromMtrlBytes(new Uint8Array(buf));
        for (const p of [name, ...extraGamePaths]) {
          const low = p.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
          newMtrlHints.set(low, texPaths);
          newMtrlHints.set(low.replace(/^.*\//, ''), texPaths);
          newMtrlHints.set(low.replace(/^.*\//, '').replace(/\.mtrl$/, ''), texPaths);
        }
      } else if (lower.endsWith('.tex')) {
        try {
          const decoded = decodeFfxivTexFile(buf);
          const keys = new Set<string>([primaryName, name, ...extraGamePaths]);
          for (const k of keys) {
            if (k) newTexEntries.push([k, decoded.texture]);
          }
        } catch (err) {
          warnings.push(`${name}: ${(err as Error).message}`);
        }
      }
    };

    for (const f of fileArray) {
      const lower = f.name.toLowerCase();
      if (lower.endsWith('.mdl') || lower.endsWith('.mtrl') || lower.endsWith('.tex')) {
        await ingestBuffer(await f.arrayBuffer(), f.name);
      } else if (lower.endsWith('.pmp') || lower.endsWith('.ttmp2') || lower.endsWith('.zip')) {
        try {
          const zip = await JSZip.loadAsync(await f.arrayBuffer());
          const fileMap = new Map<string, string[]>();
          for (const [entryPath, entry] of Object.entries(zip.files)) {
            if (!entry.dir && entryPath.toLowerCase().endsWith('.json')) {
              const mapFromJson = extractPenumbraFileMapFromJson(await entry.async('string'));
              for (const [rel, gps] of mapFromJson.entries()) {
                const cur = fileMap.get(rel) ?? [];
                for (const gp of gps) if (!cur.includes(gp)) cur.push(gp);
                fileMap.set(rel, cur);
              }
            }
          }

          const ttmpAssets = await extractTtmp2Entries(zip);
          for (const item of ttmpAssets) {
            const copy = new Uint8Array(item.bytes.byteLength);
            copy.set(item.bytes);
            await ingestBuffer(copy.buffer, item.fullPath, [item.fullPath]);
          }

          for (const [entryPath, entry] of Object.entries(zip.files)) {
            if (entry.dir) continue;
            const normRel = entryPath.replace(/\\/g, '/').replace(/^\.\//, '').toLowerCase();
            const mapped = fileMap.get(normRel) ?? [];
            if (normRel.endsWith('.mdl') || normRel.endsWith('.mtrl') || normRel.endsWith('.tex')) {
              const ab = await entry.async('arraybuffer');
              await ingestBuffer(ab, entryPath, mapped);
            } else if (
              normRel.endsWith('.png') ||
              normRel.endsWith('.jpg') ||
              normRel.endsWith('.jpeg') ||
              normRel.endsWith('.webp')
            ) {
              const blob = await entry.async('blob');
              const labels = Array.from(new Set([entryPath, ...mapped]));
              await loadImageBlob(blob, labels);
            }
          }
        } catch (err) {
          warnings.push(`${f.name}: ${(err as Error).message}`);
        }
      } else if (
        lower.endsWith('.png') ||
        lower.endsWith('.jpg') ||
        lower.endsWith('.jpeg') ||
        lower.endsWith('.webp')
      ) {
        await loadImageBlob(f, [f.name]);
      }
    }

    if (newMdls.length > 0) {
      setCustomMdls((prev) => {
        const filtered = prev.filter((p) => !newMdls.some((n) => n.fileName === p.fileName));
        return [...filtered, ...newMdls];
      });
    }
    if (newMtrlHints.size > 0) {
      setCustomMtrlHints((prev) => {
        const next = new Map(prev);
        for (const [k, v] of newMtrlHints.entries()) next.set(k, v);
        return next;
      });
    }
    if (newTexEntries.length > 0) {
      setCustomTextures((prev) => {
        const next = new Map(prev);
        for (const [k, tex] of newTexEntries) {
          next.get(k)?.dispose();
          next.set(k, tex);
        }
        return next;
      });
    }

    if (warnings.length > 0 && newMdls.length === 0 && newTexEntries.length === 0) {
      setAssetStatusNote(warnings[0]);
    } else if (newMdls.length > 0 || newTexEntries.length > 0 || newMtrlHints.size > 0) {
      setAssetStatusNote(
        `Loaded ${newMdls.length} .mdl & ${newTexEntries.length} texture(s), proportioned to ${boss.name}.`,
      );
    }
  }, [boss.name]);

  const handleClearLoadedAssets = () => {
    setCustomMdls([]);
    setCustomMtrlHints(new Map());
    setHiddenSubmeshIds(new Set());
    setSelectedSubmeshId(null);
    setAssetStatusNote(null);
    setCustomTextures((prev) => {
      for (const tex of prev.values()) tex.dispose();
      return new Map();
    });
  };

  const handleCameraPreset = (presetId: (typeof CAMERA_PRESETS)[number]['id']) => {
    const state = sceneStateRef.current;
    const preset = CAMERA_PRESETS.find((p) => p.id === presetId);
    if (!state || !preset) return;
    const dist = Math.max(1.35, state.frameRadius * 2.45);
    const dir = preset.dir.clone().normalize();
    state.transitionTargetLook = state.frameCenter.clone();
    state.transitionTargetPos = state.frameCenter.clone().addScaledVector(dir, dist);
    state.requestRender();
  };

  const handleZoomStep = (factor: number) => {
    const state = sceneStateRef.current;
    if (!state) return;
    const dir = state.camera.position.clone().sub(state.controls.target);
    const nextDist = THREE.MathUtils.clamp(dir.length() * factor, 0.35, 12.0);
    dir.normalize().multiplyScalar(nextDist);
    state.transitionTargetPos = state.controls.target.clone().add(dir);
    state.transitionTargetLook = state.controls.target.clone();
    state.requestRender();
  };

  const toggleSubmeshVisibility = (submeshId: string) => {
    setHiddenSubmeshIds((prev) => {
      const next = new Set(prev);
      if (next.has(submeshId)) next.delete(submeshId);
      else next.add(submeshId);
      return next;
    });
  };

  const hasHiddenClothes =
    hiddenSubmeshIds.size > 0 ||
    !clothVisibility.body ||
    !clothVisibility.face ||
    !clothVisibility.hair ||
    !clothVisibility.head ||
    !clothVisibility.top ||
    !clothVisibility.gloves ||
    !clothVisibility.bottoms ||
    !clothVisibility.shoes ||
    !clothVisibility.accessories;

  const toggleShowOrHideClothes = () => {
    if (hasHiddenClothes) {
      setHiddenSubmeshIds(new Set());
      onChangeClothVisibility({
        body: true,
        face: true,
        hair: true,
        head: true,
        top: true,
        gloves: true,
        bottoms: true,
        shoes: true,
        accessories: true,
      });
    } else {
      const clothIds = partListItems
        .filter(
          (item) =>
            item.sub.clothSlot !== 'body' &&
            item.sub.clothSlot !== 'face' &&
            item.sub.clothSlot !== 'hair',
        )
        .map((item) => item.sub.id);
      setHiddenSubmeshIds(new Set(clothIds));
    }
  };

  const toggleSlotGroup = (keys: ClothSlotKey[]) => {
    const anyOn = keys.some((k) => clothVisibility[k]);
    const next = {...clothVisibility};
    for (const k of keys) next[k] = !anyOn;
    onChangeClothVisibility(next);
  };

  const isDemiSubject =
    bodyModStatus?.isDemiHuman || boss.modelCode.toLowerCase().startsWith('d');

  const selectedPartItem = partListItems.find((p) => p.sub.id === selectedSubmeshId);

  return (
    <div
      className="bg-[#111827] border border-slate-800 rounded-lg overflow-hidden flex flex-col h-full"
      onDragOver={(e) => {
        e.preventDefault();
        setIsDraggingFiles(true);
      }}
      onDragLeave={() => setIsDraggingFiles(false)}
      onDrop={(e) => {
        e.preventDefault();
        setIsDraggingFiles(false);
        if (e.dataTransfer.files.length > 0) {
          void handleFilesSelected(e.dataTransfer.files);
        }
      }}
    >
      <input
        ref={fileInputRef}
        type="file"
        multiple
        accept=".mdl,.mtrl,.tex,.pmp,.ttmp2,.zip,.png,.jpg,.jpeg,.webp"
        className="hidden"
        onChange={(e) => {
          if (e.target.files && e.target.files.length > 0) {
            void handleFilesSelected(e.target.files);
            e.target.value = '';
          }
        }}
      />

      {/* Slim Single Top Bar */}
      <div className="flex flex-wrap items-center justify-between gap-2 px-3.5 py-2 border-b border-slate-800 bg-[#0E1420]">
        <div className="flex items-center gap-1.5 min-w-0">
          <h3 className="text-xs font-semibold text-slate-100 truncate">
            {boss.name}
          </h3>
          <span className="text-[11px] text-slate-400 font-mono whitespace-nowrap">
            {boss.modelCode}
          </span>
          <InfoTooltip
            align="left"
            title="Model & Parts Viewer"
            text="Displays the NPC's full model and textures automatically pieced into standard human equipment slots, deformed to match your selected Body Mod. Click a part on the 3D model or untick it in the left list to hide outer clothes."
          />
        </div>

        <div className="flex items-center gap-1.5 flex-wrap">
          <div className="inline-flex items-center gap-1">
            <label htmlFor="viewer-bodymod" className="text-[11px] text-slate-400 whitespace-nowrap">
              Body Mod:
            </label>
            <select
              id="viewer-bodymod"
              value={bodyModId}
              onChange={(e) => onChangeBodyMod(e.target.value as BodyModProportionId)}
              className="bg-[#151E2E] border border-slate-700 rounded px-2 py-1 text-[11px] text-slate-100 focus:outline-none focus:border-blue-500"
            >
              {BODY_MOD_OPTIONS.map((opt) => (
                <option key={opt.id} value={opt.id}>
                  {opt.label}
                </option>
              ))}
            </select>
            <InfoTooltip
              title="Body Mod Shape"
              text="Reshapes the character's underlying body and clothing pieces directly in the viewer to preview how Bibo+, YAS, IVCS2, TBSE, or Gen3 proportions look."
            />
          </div>

          <div className="flex items-center gap-0.5 bg-[#090E18] border border-slate-800 rounded p-0.5">
            {(
              [
                {id: 'pbr', label: 'Model'},
                {id: 'weights', label: 'Weights'},
                {id: 'wireframe', label: 'Wire'},
              ] as const
            ).map((m) => (
              <button
                key={m.id}
                type="button"
                onClick={() => setRenderMode(m.id)}
                className={`px-2 py-0.5 text-[11px] font-medium rounded transition-colors whitespace-nowrap shrink-0 ${
                  renderMode === m.id
                    ? 'bg-blue-600 text-white'
                    : 'text-slate-400 hover:text-slate-200'
                }`}
              >
                {m.label}
              </button>
            ))}
          </div>

          <label
            title="Show or hide the skeleton bone overlay"
            className="inline-flex items-center gap-1 text-[11px] text-slate-300 cursor-pointer select-none px-1.5 py-0.5 rounded border border-slate-800 bg-[#090E18] whitespace-nowrap"
          >
            <input
              type="checkbox"
              checked={showBones}
              onChange={(e) => setShowBones(e.target.checked)}
              className="rounded border-slate-600 bg-slate-900 text-blue-500"
            />
            <span>Bones</span>
          </label>

          <button
            type="button"
            onClick={() => fileInputRef.current?.click()}
            title="Load local .mdl, .tex, or .pmp/.ttmp2 mod files to inspect live in the viewer"
            className="inline-flex items-center gap-1 px-2 py-1 text-[11px] font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap shrink-0"
          >
            <FolderUp className="w-3 h-3" />
            <span>Load .mdl/.tex</span>
          </button>

          {customMdls.length > 0 && (
            <button
              type="button"
              onClick={handleClearLoadedAssets}
              title="Reset to default NPC model"
              className="p-1 rounded bg-slate-800 hover:bg-rose-900/50 text-slate-300 hover:text-rose-300 transition-colors shrink-0"
            >
              <Trash2 className="w-3.5 h-3.5" />
            </button>
          )}
        </div>
      </div>

      {/* Body Mod, Smallclothes & Glamourer Recognition Status Strip */}
      {(bodyModStatus || isDemiSubject || bodyModId !== 'native' || activeGlamourerProfile || hasInjectedBones) && (
        <div
          className={`px-3.5 py-1.5 border-b border-slate-800/80 text-[11px] flex flex-wrap items-center justify-between gap-2 ${
            bodyModStatus?.penumbraRecognizedAsHuman || activeGlamourerProfile
              ? 'bg-emerald-950/35 text-emerald-300'
              : 'bg-[#0C1320] text-sky-300'
          }`}
        >
          <span className="font-medium truncate">
            {activeGlamourerProfile ? (
              <>
                Glamourer Active: {activeGlamourerProfile.profileName}
                {glamourerOverrides && glamourerOverrides.mods.length > 0
                  ? ` · Mods: ${glamourerOverrides.mods.join(', ')}`
                  : ''}
                {forceSmallclothes ? ' · Body Skin & Smallclothes (e0000)' : ''}
              </>
            ) : bodyModStatus ? (
              bodyModStatus.isDemiHuman ? (
                bodyModStatus.penumbraRecognizedAsHuman ? (
                  <>
                    Body Mod: {bodyModStatus.bodyModName} ({bodyModStatus.importedBoneCount} bones, Skin &amp;
                    Smallclothes e0000) · Human Mode ({bodyModStatus.humanBaseCode}) in &apos;
                    {bodyModStatus.collectionName}&apos;
                  </>
                ) : (
                  <>
                    Body Mod: {bodyModStatus.bodyModName} ({bodyModStatus.importedBoneCount} bones, Skin &amp;
                    Smallclothes e0000) · Demi-Human ({bodyModStatus.humanBaseCode})
                  </>
                )
              ) : (
                <>
                  Body Mod: {bodyModStatus.bodyModName} ({bodyModStatus.importedBoneCount} bones, Skin &amp;
                  Smallclothes e0000) · Live on {bodyModStatus.subjectName}
                </>
              )
            ) : hasInjectedBones ? (
              <>Bone Injection Active · Skin (b0001) &amp; Smallclothes (e0000) applied on {boss.name}</>
            ) : isDemiSubject ? (
              bodyModId !== 'native' ? (
                <>
                  Demi-Human ({boss.modelCode}) · Auto-Human Skin &amp; Smallclothes (e0000):{' '}
                  {BODY_MOD_OPTIONS.find((o) => o.id === bodyModId)?.label}
                </>
              ) : (
                <>Demi-Human Subject ({boss.modelCode}) · Apply a Body Mod or inject bones for Skin &amp; Smallclothes (e0000)</>
              )
            ) : (
              <>Body Mod Skin &amp; Smallclothes (e0000): {BODY_MOD_OPTIONS.find((o) => o.id === bodyModId)?.label}</>
            )}
          </span>
        </div>
      )}

      {/* Proteus 2-Pane Split: Left Part List | Right Shaded 3D Viewport */}
      <div className="flex-1 flex flex-col md:flex-row min-h-0">
        {/* Left Pane: Friendly Instructions + Category Toggles + Numbered Checkboxes */}
        <div className="w-full md:w-[270px] lg:w-[295px] shrink-0 border-b md:border-b-0 md:border-r border-slate-800 bg-[#181D27] flex flex-col max-h-[240px] md:max-h-none">
          <div className="px-3.5 py-3 border-b border-slate-800/80 space-y-2">
            <p className="text-[11px] leading-relaxed text-slate-200">
              Choose a part here or click it on the model. Toggle groups or boxes to inspect body, hair, face, clothes, and accessories.
            </p>
            <div className="flex items-center justify-between gap-2 text-[11px]">
              <span className="text-slate-400 tabular-nums">
                {partListItems.length} parts
              </span>
              <button
                type="button"
                onClick={toggleShowOrHideClothes}
                className="text-blue-400 hover:text-blue-300 font-medium whitespace-nowrap"
              >
                {hasHiddenClothes ? 'Show All Parts' : 'Hide Clothes'}
              </button>
            </div>
            <div className="flex flex-wrap items-center gap-1.5 pt-0.5 text-[10px]">
              {(
                [
                  {label: 'Body', keys: ['body'] as ClothSlotKey[]},
                  {label: 'Face', keys: ['face'] as ClothSlotKey[]},
                  {label: 'Hair', keys: ['hair'] as ClothSlotKey[]},
                  {
                    label: 'Clothes',
                    keys: ['head', 'top', 'gloves', 'bottoms', 'shoes'] as ClothSlotKey[],
                  },
                  {label: 'Acc', keys: ['accessories'] as ClothSlotKey[]},
                ] as const
              ).map((grp) => {
                const active = grp.keys.some((k) => clothVisibility[k]);
                return (
                  <button
                    key={grp.label}
                    type="button"
                    onClick={() => toggleSlotGroup([...grp.keys])}
                    className={`px-1.5 py-0.5 rounded border transition-colors ${
                      active
                        ? 'bg-blue-600/20 border-blue-500/50 text-blue-200'
                        : 'bg-[#0F141F] border-slate-800 text-slate-500 hover:text-slate-300'
                    }`}
                  >
                    {grp.label}
                  </button>
                );
              })}
            </div>
          </div>

          <div className="flex-1 overflow-y-auto px-2 py-2 space-y-3">
            {[
              {title: 'Body Anatomy', items: anatomyPartItems},
              {title: 'Clothes & Gear', items: clothPartItems},
            ]
              .filter((section) => section.items.length > 0)
              .map((section) => (
                <div key={section.title} className="space-y-1">
                  <div className="flex items-center justify-between px-2 pb-1 border-b border-slate-800/80 text-[11px] font-medium text-slate-400">
                    <span>{section.title}</span>
                    <span className="tabular-nums">{section.items.length}</span>
                  </div>
                  {section.items.map((item) => {
                    const hidden =
                      hiddenSubmeshIds.has(item.sub.id) || !clothVisibility[item.sub.clothSlot];
                    const selected = selectedSubmeshId === item.sub.id;
                    const isLinked = connectedSubmeshIds.has(item.sub.id);
                    const swatchCss = `rgb(${item.rgb[0]}, ${item.rgb[1]}, ${item.rgb[2]})`;

                    return (
                      <div
                        key={item.sub.id}
                        ref={(el) => {
                          if (el) partRowRefs.current.set(item.sub.id, el);
                          else partRowRefs.current.delete(item.sub.id);
                        }}
                        onClick={() => setSelectedSubmeshId(item.sub.id)}
                        className={`flex items-center gap-2 px-2 py-1.5 rounded text-xs cursor-pointer transition-colors ${
                          selected
                            ? 'bg-blue-600/20 border border-blue-500/60 text-slate-50'
                            : isLinked
                              ? 'bg-amber-500/12 border border-amber-500/45 text-amber-50'
                              : 'border border-transparent hover:bg-slate-800/60 text-slate-200'
                        }`}
                      >
                        <input
                          type="checkbox"
                          checked={!hidden}
                          onClick={(e) => e.stopPropagation()}
                          onChange={() => {
                            if (!clothVisibility[item.sub.clothSlot]) {
                              onChangeClothVisibility({
                                ...clothVisibility,
                                [item.sub.clothSlot]: true,
                              });
                            } else {
                              toggleSubmeshVisibility(item.sub.id);
                            }
                          }}
                          aria-label={`Toggle ${item.label}`}
                          className="rounded border-slate-600 bg-slate-900 text-rose-400 focus:ring-rose-400 shrink-0"
                        />

                        <span
                          aria-hidden="true"
                          className={`w-3.5 h-3.5 rounded-full border shrink-0 ${
                            isLinked
                              ? 'border-amber-300 ring-2 ring-amber-400/60'
                              : 'border-white/25'
                          }`}
                          style={{backgroundColor: swatchCss}}
                        />

                        <div className="min-w-0 flex-1 flex items-baseline justify-between gap-1.5">
                          <span
                            className={`truncate text-[11px] font-medium ${
                              hidden
                                ? 'text-slate-500 line-through'
                                : isLinked
                                  ? 'text-amber-200'
                                  : 'text-slate-100'
                            }`}
                          >
                            <span className="font-mono text-slate-400 mr-1">{item.code}</span>
                            <span className="text-[10px] text-slate-400 mr-1">
                              [{item.slotLabel}]
                            </span>
                            {item.label}
                          </span>
                          <span className="text-[10px] tabular-nums whitespace-nowrap shrink-0 text-slate-400">
                            {isLinked && !selected && (
                              <span className="text-amber-300 font-medium mr-1">Linked ·</span>
                            )}
                            {item.sub.triangleCount.toLocaleString()} tris
                          </span>
                        </div>
                      </div>
                    );
                  })}
                </div>
              ))}
          </div>
        </div>

        {/* Right Pane: Uncluttered 3D Viewport */}
        <div
          className={`relative flex-1 bg-[#131926] select-none ${
            compact ? 'min-h-[340px]' : 'min-h-[440px]'
          }`}
        >
          <div ref={mountRef} className="absolute inset-0 cursor-grab active:cursor-grabbing" />

          {webglError && (
            <div className="absolute inset-0 bg-[#131926] flex flex-col items-center justify-center p-6 text-center text-xs text-slate-300">
              <p className="font-medium text-slate-100 mb-1">3D Viewport Unavailable</p>
              <p className="text-slate-400 max-w-sm mb-3">
                WebGL graphics acceleration could not be started in this browser session. Parts inspection and bone controls remain active.
              </p>
              <button
                type="button"
                onClick={() => setWebglRetryNonce((n) => n + 1)}
                className="px-3 py-1.5 rounded bg-blue-600 hover:bg-blue-500 text-white text-xs font-medium transition-colors"
              >
                Retry 3D Viewport
              </button>
            </div>
          )}

          {!webglError && contextLost && (
            <div className="absolute inset-0 bg-[#131926] flex flex-col items-center justify-center p-6 text-center text-xs text-slate-300">
              <p className="font-medium text-slate-100 mb-1">3D Viewport Paused</p>
              <p className="text-slate-400">WebGL graphics context is restoring...</p>
            </div>
          )}

          {isDraggingFiles && (
            <div className="pointer-events-none absolute inset-3 rounded-lg border-2 border-dashed border-blue-400 bg-slate-950/75 flex items-center justify-center text-xs font-medium text-blue-200">
              Drop .mdl, .tex, .pmp, or .ttmp2 files to preview in the viewer
            </div>
          )}

          {/* Compact Corner Camera Controls */}
          <div className="absolute top-2.5 right-2.5 flex items-center gap-1 bg-[#0B101A]/90 border border-slate-800 rounded p-1">
            {CAMERA_PRESETS.map((preset) => (
              <button
                key={preset.id}
                type="button"
                onClick={() => handleCameraPreset(preset.id)}
                className="px-1.5 py-0.5 text-[10px] font-medium rounded text-slate-300 hover:text-white hover:bg-slate-800 transition-colors whitespace-nowrap"
              >
                {preset.label}
              </button>
            ))}
            <button
              type="button"
              onClick={() => handleZoomStep(0.84)}
              title="Zoom in"
              className="p-1 rounded text-slate-300 hover:text-white hover:bg-slate-800 transition-colors"
            >
              <ZoomIn className="w-3 h-3" />
            </button>
            <button
              type="button"
              onClick={() => handleZoomStep(1.18)}
              title="Zoom out"
              className="p-1 rounded text-slate-300 hover:text-white hover:bg-slate-800 transition-colors"
            >
              <ZoomOut className="w-3 h-3" />
            </button>
            <button
              type="button"
              onClick={() => handleCameraPreset('three_quarter')}
              title="Reset view"
              className="p-1 rounded text-slate-300 hover:text-white hover:bg-slate-800 transition-colors"
            >
              <RotateCcw className="w-3 h-3" />
            </button>
          </div>

          {assetStatusNote && (
            <div className="pointer-events-none absolute top-2.5 left-2.5 bg-[#0B101A]/90 border border-slate-800 rounded px-2.5 py-1 text-[11px] text-emerald-300">
              {assetStatusNote}
            </div>
          )}
        </div>
      </div>

      {/* Minimal Bottom Status Strip */}
      <div className="px-3.5 py-2 border-t border-slate-800 bg-[#0E1420] flex flex-wrap items-center justify-between gap-2 text-[11px] text-slate-400">
        <div className="truncate min-w-0">
          {hoveredPartLabel ? (
            <span className="text-blue-300">Hover: {hoveredPartLabel}</span>
          ) : selectedPartItem ? (
            <span className="text-slate-200">
              Selected: <span className="font-mono text-blue-300">{selectedPartItem.code}</span>{' '}
              {selectedPartItem.label} ({selectedPartItem.slotLabel})
            </span>
          ) : selectedBoneName && showBones ? (
            <span className="text-amber-300 font-mono">Bone: {selectedBoneName}</span>
          ) : (
            <span>Click any part on the model to select · Drag to orbit · Scroll to zoom</span>
          )}
        </div>
        <span className="tabular-nums whitespace-nowrap">
          {partListItems.filter((i) => !hiddenSubmeshIds.has(i.sub.id)).length}/{partListItems.length} visible
        </span>
      </div>
    </div>
  );
}

function clearSkeletonOverlay(state: {
  skeletonOverlayGroup: THREE.Group;
  jointMeshes: THREE.Mesh[];
  boneLineSegments: THREE.LineSegments | null;
}) {
  const disposedGeoms = new Set<THREE.BufferGeometry>();
  while (state.skeletonOverlayGroup.children.length > 0) {
    const child = state.skeletonOverlayGroup.children[0];
    state.skeletonOverlayGroup.remove(child);
    const geom = (child as THREE.Mesh).geometry;
    if (geom && !disposedGeoms.has(geom)) {
      geom.dispose();
      disposedGeoms.add(geom);
    }
    const mat = (child as THREE.Mesh).material;
    if (Array.isArray(mat)) mat.forEach((m) => m.dispose());
    else if (mat) mat.dispose();
  }
  state.jointMeshes = [];
  state.boneLineSegments = null;
}

function buildSkeletonOverlay(
  state: {
    skeletonOverlayGroup: THREE.Group;
    jointMeshes: THREE.Mesh[];
    boneLineSegments: THREE.LineSegments | null;
  },
  rig: BuiltRigScene,
) {
  const {skeletonOverlayGroup} = state;
  const sphereGeom = new THREE.SphereGeometry(0.014, 10, 10);

  const pairs: [THREE.Bone, THREE.Bone][] = [];
  for (const bone of rig.skeleton.bones) {
    if (bone.parent && (bone.parent as THREE.Bone).isBone) {
      pairs.push([bone.parent as THREE.Bone, bone]);
    }
    const mat = new THREE.MeshBasicMaterial({
      color: 0x38bdf8,
      depthTest: false,
      transparent: true,
      opacity: 0.92,
    });
    const jm = new THREE.Mesh(sphereGeom, mat);
    jm.renderOrder = 10;
    jm.layers.enable(1);
    jm.userData.boneName = bone.name;
    jm.userData.bone = bone;
    skeletonOverlayGroup.add(jm);
    state.jointMeshes.push(jm);
  }

  const linePos = new Float32Array(pairs.length * 6);
  const lineColors = new Float32Array(pairs.length * 6);
  for (let i = 0; i < pairs.length; i++) {
    lineColors[i * 6] = 0.36;
    lineColors[i * 6 + 1] = 0.62;
    lineColors[i * 6 + 2] = 0.96;
    lineColors[i * 6 + 3] = 0.36;
    lineColors[i * 6 + 4] = 0.62;
    lineColors[i * 6 + 5] = 0.96;
  }
  const lineGeom = new THREE.BufferGeometry();
  lineGeom.setAttribute('position', new THREE.BufferAttribute(linePos, 3));
  lineGeom.setAttribute('color', new THREE.BufferAttribute(lineColors, 3));
  const lineMat = new THREE.LineBasicMaterial({
    vertexColors: true,
    transparent: true,
    opacity: 0.78,
    depthTest: false,
  });
  const lines = new THREE.LineSegments(lineGeom, lineMat);
  lines.renderOrder = 9;
  lines.userData.pairs = pairs;
  skeletonOverlayGroup.add(lines);
  state.boneLineSegments = lines;

  updateSkeletonOverlayPositions(state);
}

const _tmpVecA = new THREE.Vector3();
const _tmpVecB = new THREE.Vector3();

function updateSkeletonOverlayPositions(state: {
  jointMeshes: THREE.Mesh[];
  boneLineSegments: THREE.LineSegments | null;
}) {
  for (const jm of state.jointMeshes) {
    const bone = jm.userData.bone as THREE.Bone | undefined;
    if (bone) {
      bone.getWorldPosition(_tmpVecA);
      jm.position.copy(_tmpVecA);
    }
  }
  const lines = state.boneLineSegments;
  if (lines) {
    const pairs = lines.userData.pairs as [THREE.Bone, THREE.Bone][] | undefined;
    const posAttr = lines.geometry.attributes.position as THREE.BufferAttribute | undefined;
    if (pairs && posAttr) {
      for (let i = 0; i < pairs.length; i++) {
        pairs[i][0].getWorldPosition(_tmpVecA);
        pairs[i][1].getWorldPosition(_tmpVecB);
        posAttr.setXYZ(i * 2, _tmpVecA.x, _tmpVecA.y, _tmpVecA.z);
        posAttr.setXYZ(i * 2 + 1, _tmpVecB.x, _tmpVecB.y, _tmpVecB.z);
      }
      posAttr.needsUpdate = true;
    }
  }
}
