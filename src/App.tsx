import {useEffect, useMemo, useState} from 'react';
import {Download, RefreshCw, Search} from 'lucide-react';
import {DevPluginFilesPanel} from './components/DevPluginFilesPanel';
import {GlamourerNpcPanel} from './components/GlamourerNpcPanel';
import {ModImportPanel} from './components/ModImportPanel';
import {RigViewport} from './components/RigViewport';
import {
  DEMIHUMAN_CATALOG,
  EXPANSION_OPTIONS,
  NORMAL_NPC_CATALOG,
  normalNpcToActorModel,
} from './data/demihumans';
import {BODY_MOD_PACKS, BOSS_PRESETS} from './data/ffxivSkeletons';
import {PLUGIN_SOURCE_FILES} from './data/pluginFiles';
import type {
  ActiveBodyModStatus,
  ActorCategoryKind,
  BodyModProportionId,
  BoneInjectionRule,
  BossNpcModel,
  ClothVisibility,
  DemihumanEntry,
  ExpansionId,
  GlamourerNpcProfile,
  ImportedModBundle,
  ImportedSkinTexture,
} from './types/boneforge';
import {createRuleId, downloadDevPluginZip} from './utils/modImporter';

type WorkspaceSection = 'viewer' | 'importer' | 'glamourer' | 'files';

const GLAMOURER_STORAGE_KEY = 'boneforge_glamourer_profiles_v1';

function loadSavedGlamourerProfiles(): GlamourerNpcProfile[] {
  try {
    const raw = localStorage.getItem(GLAMOURER_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw) as unknown;
    return Array.isArray(parsed) ? (parsed as GlamourerNpcProfile[]) : [];
  } catch {
    return [];
  }
}

function normalizeActorBaseName(name: string): string {
  const paren = name.indexOf('(');
  const slash = name.indexOf('/');
  let end = name.length;
  if (paren > 0) end = Math.min(end, paren);
  if (slash > 0) end = Math.min(end, slash);
  return name.slice(0, end).trim().toLowerCase();
}

function demihumanToActorModel(d: DemihumanEntry): BossNpcModel {
  return {
    id: d.id,
    name: d.name,
    subtitle: `${d.category} · ${d.defaultHumanBase}`,
    modelCode: d.assetCode,
    modelId: d.modelCharaId,
    partialSkeletons: 2,
    expansion: d.expansion,
    actorCategory: 'Demi-Human',
    description: d.notes,
    nativeBones: d.nativeBones,
    recommendedRules: d.humanConversionRules,
  };
}

function buildInitialRulesMap(): Record<string, BoneInjectionRule[]> {
  const initial: Record<string, BoneInjectionRule[]> = {};
  for (const boss of BOSS_PRESETS) {
    initial[boss.id] = boss.recommendedRules.map((r) => ({
      ...r,
      id: createRuleId(),
    }));
  }
  for (const demi of DEMIHUMAN_CATALOG) {
    initial[demi.id] = demi.humanConversionRules.map((r) => ({
      ...r,
      id: createRuleId(),
    }));
  }
  for (const npc of NORMAL_NPC_CATALOG) {
    const converted = normalNpcToActorModel(npc);
    initial[npc.id] = converted.recommendedRules.map((r) => ({
      ...r,
      id: createRuleId(),
    }));
  }
  return initial;
}

const EXPANSION_SHORT_MAP: Record<Exclude<ExpansionId, 'ALL'>, string> = {
  ARR: 'ARR',
  HW: 'HW',
  SB: 'SB',
  SHB: 'ShB',
  EW: 'EW',
  DT: 'DT',
};

export default function App() {
  const [section, setSection] = useState<WorkspaceSection>('viewer');
  const [demihumanEntries, setDemihumanEntries] = useState<DemihumanEntry[]>(() => DEMIHUMAN_CATALOG);
  const [selectedActorId, setSelectedActorId] = useState<string>('titania');
  const [rulesByActor, setRulesByActor] = useState<Record<string, BoneInjectionRule[]>>(buildInitialRulesMap);
  const [selectedBoneName, setSelectedBoneName] = useState<string | null>('j_mune_l');
  const [bodyModId, setBodyModId] = useState<BodyModProportionId>('native');
  const [humanBaseCode, setHumanBaseCode] = useState<string>('c0201');
  const [autoApplyPenumbraSwap, setAutoApplyPenumbraSwap] = useState(false);
  const [autoApplyGlamourerMorph, setAutoApplyGlamourerMorph] = useState(false);

  const [npcSearchQuery, setNpcSearchQuery] = useState('');
  const [npcExpansionFilter, setNpcExpansionFilter] = useState<ExpansionId>('ALL');
  const [npcCategoryFilter, setNpcCategoryFilter] = useState<'ALL' | ActorCategoryKind>('ALL');

  const [glamourerProfiles, setGlamourerProfiles] = useState<GlamourerNpcProfile[]>(loadSavedGlamourerProfiles);
  useEffect(() => {
    try {
      localStorage.setItem(GLAMOURER_STORAGE_KEY, JSON.stringify(glamourerProfiles));
    } catch {
      // Ignore storage quota errors
    }
  }, [glamourerProfiles]);

  const [clothVisibility, setClothVisibility] = useState<ClothVisibility>({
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
  const [bodyModStatuses, setBodyModStatuses] = useState<Record<string, ActiveBodyModStatus>>({});
  const [injectedBoneActorIds, setInjectedBoneActorIds] = useState<Record<string, boolean>>({});
  const [importedSkinByActor, setImportedSkinByActor] = useState<Record<string, ImportedSkinTexture>>({});
  const [importedAssetsByActor, setImportedAssetsByActor] = useState<Record<string, ImportedModBundle>>({});
  const [bannerMessage, setBannerMessage] = useState<string | null>(null);

  const allActorModels = useMemo<BossNpcModel[]>(() => {
    const raw = [
      ...BOSS_PRESETS,
      ...demihumanEntries.map(demihumanToActorModel),
      ...NORMAL_NPC_CATALOG.map(normalNpcToActorModel),
    ];
    const mergedByName = new Map<string, BossNpcModel>();
    for (const item of raw) {
      const key = normalizeActorBaseName(item.name) || item.id;
      const existing = mergedByName.get(key);
      if (!existing) {
        mergedByName.set(key, item);
        continue;
      }
      const codeParts = new Set(
        `${existing.modelCode} / ${item.modelCode}`
          .split('/')
          .map((s) => s.trim())
          .filter(Boolean),
      );
      const boneMap = new Map(existing.nativeBones.map((b) => [b.name.toLowerCase(), b]));
      for (const b of item.nativeBones) {
        if (!boneMap.has(b.name.toLowerCase())) boneMap.set(b.name.toLowerCase(), b);
      }
      const ruleMap = new Map(existing.recommendedRules.map((r) => [r.boneName.toLowerCase(), r]));
      for (const r of item.recommendedRules) {
        if (!ruleMap.has(r.boneName.toLowerCase())) ruleMap.set(r.boneName.toLowerCase(), r);
      }
      mergedByName.set(key, {
        ...existing,
        modelCode: Array.from(codeParts).join(' / '),
        expansion: existing.expansion ?? item.expansion,
        actorCategory: existing.actorCategory ?? item.actorCategory,
        nativeBones: Array.from(boneMap.values()),
        recommendedRules: Array.from(ruleMap.values()),
      });
    }
    return Array.from(mergedByName.values());
  }, [demihumanEntries]);

  const filteredActors = useMemo(() => {
    const q = npcSearchQuery.trim().toLowerCase();
    return allActorModels.filter((actor) => {
      if (npcExpansionFilter !== 'ALL' && actor.expansion !== npcExpansionFilter) {
        return false;
      }
      if (npcCategoryFilter !== 'ALL' && (actor.actorCategory ?? 'Boss') !== npcCategoryFilter) {
        return false;
      }
      if (!q) return true;
      return (
        actor.name.toLowerCase().includes(q) ||
        actor.modelCode.toLowerCase().includes(q) ||
        actor.subtitle.toLowerCase().includes(q) ||
        String(actor.modelId).includes(q)
      );
    });
  }, [allActorModels, npcSearchQuery, npcExpansionFilter, npcCategoryFilter]);

  const activeActor = useMemo(
    () => allActorModels.find((a) => a.id === selectedActorId) ?? allActorModels[0],
    [allActorModels, selectedActorId],
  );

  const activeRules = useMemo(
    () => rulesByActor[activeActor.id] ?? [],
    [rulesByActor, activeActor.id],
  );

  const isActiveDemiHuman = useMemo(
    () =>
      demihumanEntries.some((d) => d.id === activeActor.id) ||
      activeActor.modelCode.toLowerCase().startsWith('d'),
    [demihumanEntries, activeActor],
  );

  const findMatchingGlamourerProfile = (actor: BossNpcModel): GlamourerNpcProfile | null => {
    const cleanName = normalizeActorBaseName(actor.name);
    return (
      glamourerProfiles.find(
        (p) =>
          (actor.modelId > 0 && p.modelId === actor.modelId) ||
          (cleanName.length > 0 && p.actorNamePattern.trim().toLowerCase() === cleanName),
      ) ?? null
    );
  };

  const activeGlamourerProfile = useMemo(
    () => findMatchingGlamourerProfile(activeActor),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [glamourerProfiles, activeActor],
  );

  const handleReloadDatabase = () => {
    setDemihumanEntries([]);
    setBodyModStatuses({});
    setInjectedBoneActorIds({});
    setImportedSkinByActor({});
    setImportedAssetsByActor({});
    setDemihumanEntries(DEMIHUMAN_CATALOG);
    setRulesByActor(buildInitialRulesMap());
    const nextFirst = DEMIHUMAN_CATALOG[0];
    if (nextFirst) {
      setSelectedActorId(nextFirst.id);
      setHumanBaseCode(nextFirst.defaultHumanBase);
      setSelectedBoneName(nextFirst.humanConversionRules[0]?.boneName ?? null);
    }
    setBannerMessage(
      `Reloaded database: ${BOSS_PRESETS.length} bosses, ${DEMIHUMAN_CATALOG.length} demi-humans, ${NORMAL_NPC_CATALOG.length} normal NPCs.`,
    );
  };

  const applyBodyModConversionStatus = (
    bodyModName: string,
    presetId: BodyModProportionId,
    boneCount: number,
    notice: string,
  ) => {
    const penumbraHuman = isActiveDemiHuman && autoApplyPenumbraSwap;
    setInjectedBoneActorIds((prev) => ({...prev, [activeActor.id]: true}));
    setBodyModStatuses((prev) => ({
      ...prev,
      [activeActor.id]: {
        actorId: activeActor.id,
        subjectName: activeActor.name,
        bodyModName,
        presetId,
        isDemiHuman: isActiveDemiHuman,
        humanBaseCode,
        collectionName: penumbraHuman ? 'Default' : 'Viewer Preview',
        penumbraRecognizedAsHuman: penumbraHuman,
        glamourerHumanActive: isActiveDemiHuman && autoApplyGlamourerMorph,
        importedBoneCount: boneCount,
        overwroteSkinAndSections: true,
      },
    }));
    setBannerMessage(
      penumbraHuman
        ? `${notice} Auto-converted ${activeActor.name} to Human (${humanBaseCode}) with Body Skin & Smallclothes (e0000).`
        : notice,
    );
  };

  const handleAddOrMergeRules = (
    incoming: BoneInjectionRule[],
    overwrite: boolean,
    notice: string,
    bodyModMeta?: {
      bodyModName: string;
      presetId: BodyModProportionId;
      extractedSkinTex?: ImportedSkinTexture | null;
      importedAssets?: ImportedModBundle | null;
      isExplicitBodyMod?: boolean;
    },
  ) => {
    setRulesByActor((prev) => {
      if (overwrite) {
        return {
          ...prev,
          [activeActor.id]: incoming.map((item) => ({...item, id: item.id || createRuleId()})),
        };
      }
      const current = [...(prev[activeActor.id] ?? [])];
      for (const item of incoming) {
        const idx = current.findIndex(
          (r) => r.boneName.toLowerCase() === item.boneName.toLowerCase(),
        );
        if (idx < 0) {
          current.push(item);
        }
      }
      return {...prev, [activeActor.id]: current};
    });

    if (bodyModMeta?.extractedSkinTex) {
      const tex = bodyModMeta.extractedSkinTex;
      setImportedSkinByActor((prev) => ({...prev, [activeActor.id]: tex}));
    } else if (bodyModMeta?.isExplicitBodyMod) {
      setImportedSkinByActor((prev) => {
        if (!prev[activeActor.id]) return prev;
        const next = {...prev};
        delete next[activeActor.id];
        return next;
      });
    }

    if (bodyModMeta?.importedAssets) {
      const bundle = bodyModMeta.importedAssets;
      setImportedAssetsByActor((prev) => ({...prev, [activeActor.id]: bundle}));
    } else if (bodyModMeta?.isExplicitBodyMod) {
      setImportedAssetsByActor((prev) => {
        if (!prev[activeActor.id]) return prev;
        const next = {...prev};
        delete next[activeActor.id];
        return next;
      });
    }

    if (bodyModMeta?.isExplicitBodyMod) {
      applyBodyModConversionStatus(
        bodyModMeta.bodyModName,
        bodyModMeta.presetId,
        incoming.length,
        notice,
      );
    } else if (incoming.length > 0) {
      applyBodyModConversionStatus(
        bodyModMeta?.bodyModName ?? 'Injected Human Bones',
        bodyModMeta?.presetId ?? bodyModId,
        incoming.length,
        `${notice} Applied b0001 skin textures & Smallclothes (e0000).`,
      );
    } else {
      setBannerMessage(notice);
    }
    if (incoming.length > 0) {
      setSelectedBoneName(incoming[0].boneName);
    }
  };

  const handleChangeBodyMod = (modId: BodyModProportionId) => {
    setBodyModId(modId);
    if (modId === 'native') {
      const baseline = activeActor.recommendedRules.map((r) => ({
        ...r,
        id: createRuleId(),
      }));
      setRulesByActor((prev) => ({...prev, [activeActor.id]: baseline}));
      setInjectedBoneActorIds((prev) => {
        if (!prev[activeActor.id]) return prev;
        const next = {...prev};
        delete next[activeActor.id];
        return next;
      });
      setImportedSkinByActor((prev) => {
        if (!prev[activeActor.id]) return prev;
        const next = {...prev};
        delete next[activeActor.id];
        return next;
      });
      setImportedAssetsByActor((prev) => {
        if (!prev[activeActor.id]) return prev;
        const next = {...prev};
        delete next[activeActor.id];
        return next;
      });
      setBodyModStatuses((prev) => {
        if (!prev[activeActor.id]) return prev;
        const next = {...prev};
        delete next[activeActor.id];
        return next;
      });
      setBannerMessage(`Restored native proportions & textures on ${activeActor.name}.`);
      return;
    }

    const pack = BODY_MOD_PACKS.find((p) => p.id === modId);
    if (pack) {
      const nextRules = pack.bones.map((b) => ({...b, id: createRuleId()}));
      setRulesByActor((prev) => ({...prev, [activeActor.id]: nextRules}));
      if (nextRules.length > 0) setSelectedBoneName(nextRules[0].boneName);
      applyBodyModConversionStatus(
        pack.name,
        modId,
        nextRules.length,
        `Applied ${pack.shortName} bones, skin & Smallclothes (e0000) to ${activeActor.name}.`,
      );
    }
  };

  const handleSelectActorFromDirectory = (actor: BossNpcModel) => {
    setSelectedActorId(actor.id);
    setBodyModId(bodyModStatuses[actor.id]?.presetId ?? 'native');
    const codeMatch = actor.subtitle.toLowerCase().match(/\bc\d{4}\b/);
    if (codeMatch) {
      setHumanBaseCode(codeMatch[0]);
    }
    const modelRules = rulesByActor[actor.id] ?? [];
    setSelectedBoneName(modelRules[0]?.boneName ?? null);
    setBannerMessage(`Selected ${actor.name} (${actor.modelCode}).`);
  };

  const handleSaveGlamourerProfile = (profile: GlamourerNpcProfile) => {
    let overwrote = false;
    setGlamourerProfiles((prev) => {
      const existsIdx = prev.findIndex(
        (p) =>
          p.id === profile.id ||
          (p.actorNamePattern &&
            p.actorNamePattern.toLowerCase() === profile.actorNamePattern.toLowerCase()) ||
          (p.modelId > 0 && p.modelId === profile.modelId),
      );
      if (existsIdx >= 0) {
        overwrote = true;
        const next = [...prev];
        next[existsIdx] = {...profile, id: prev[existsIdx].id};
        return next;
      }
      return [profile, ...prev];
    });
    return {overwrote};
  };

  const handleDeleteGlamourerProfile = (id: string) => {
    setGlamourerProfiles((prev) => prev.filter((p) => p.id !== id));
    setBannerMessage('Removed saved Glamourer NPC override profile.');
  };

  const handleToggleGlamourerAutoApply = (id: string, autoApply: boolean) => {
    setGlamourerProfiles((prev) => prev.map((p) => (p.id === id ? {...p, autoApply} : p)));
  };

  const handleImportGlamourerProfiles = (incoming: GlamourerNpcProfile[]) => {
    setGlamourerProfiles((prev) => {
      const byKey = new Map(
        prev.map((p) => [
          (p.actorNamePattern || (p.modelId > 0 ? `model:${p.modelId}` : p.id)).toLowerCase(),
          p,
        ]),
      );
      for (const p of incoming) {
        const key = (p.actorNamePattern || (p.modelId > 0 ? `model:${p.modelId}` : p.id)).toLowerCase();
        const existing = byKey.get(key);
        byKey.set(key, existing ? {...p, id: existing.id} : p);
      }
      const seenIds = new Set<string>();
      return Array.from(byKey.values()).map((p, idx) => {
        if (!seenIds.has(p.id)) {
          seenIds.add(p.id);
          return p;
        }
        const uniqueId = `${p.id}_${idx}`;
        seenIds.add(uniqueId);
        return {...p, id: uniqueId};
      });
    });
  };

  const handleDownloadDevPlugin = async () => {
    try {
      await downloadDevPluginZip(
        PLUGIN_SOURCE_FILES,
        activeActor.name,
        activeActor.modelId,
        activeRules,
      );
      setBannerMessage('Downloaded BoneForge-DevPlugin-DropIn.zip.');
    } catch (err) {
      setBannerMessage(
        err instanceof Error ? `Packaging failed: ${err.message}` : 'Packaging failed.',
      );
    }
  };

  return (
    <div className="min-h-screen bg-[#0B0F17] text-slate-100 flex flex-col">
      {/* 3-Zone Top Bar */}
      <header className="border-b border-slate-800/90 bg-[#0D121C]">
        <div className="max-w-[1440px] mx-auto px-6 h-16 flex items-center justify-between gap-8">
          <a
            href="#viewer"
            onClick={(e) => {
              e.preventDefault();
              setSection('viewer');
            }}
            className="font-display text-lg font-bold tracking-tight text-slate-50 whitespace-nowrap shrink-0"
          >
            BoneForge
          </a>

          <nav className="hidden md:flex items-center gap-6 text-sm font-medium">
            {(
              [
                {id: 'viewer', label: 'Model Viewer'},
                {id: 'importer', label: 'Body Mods & Swap'},
                {id: 'glamourer', label: 'Glamourer NPCs'},
                {id: 'files', label: 'Dev Plugin'},
              ] as const
            ).map((nav) => (
              <button
                key={nav.id}
                type="button"
                onClick={() => setSection(nav.id)}
                className={`whitespace-nowrap shrink-0 py-1 border-b-2 transition-colors ${
                  section === nav.id
                    ? 'text-slate-50 border-blue-500'
                    : 'text-slate-400 border-transparent hover:text-slate-200'
                }`}
              >
                {nav.label}
              </button>
            ))}
          </nav>

          <div className="shrink-0">
            <button
              type="button"
              onClick={() => void handleDownloadDevPlugin()}
              className="inline-flex items-center gap-2 px-4 py-2 text-xs font-medium bg-blue-600 hover:bg-blue-500 text-white rounded-md transition-colors whitespace-nowrap shrink-0"
            >
              <Download className="w-3.5 h-3.5" />
              <span>Download Dev Plugin</span>
            </button>
          </div>
        </div>

        {/* Mobile Nav Fallback */}
        <div className="md:hidden px-4 pb-3 flex items-center gap-2 overflow-x-auto">
          {(
            [
              {id: 'viewer', label: 'Model Viewer'},
              {id: 'importer', label: 'Body Mods'},
              {id: 'glamourer', label: 'Glamourer NPCs'},
              {id: 'files', label: 'Dev Plugin'},
            ] as const
          ).map((nav) => (
            <button
              key={nav.id}
              type="button"
              onClick={() => setSection(nav.id)}
              className={`px-3 py-1.5 text-xs font-medium rounded whitespace-nowrap shrink-0 ${
                section === nav.id ? 'bg-blue-600 text-white' : 'bg-slate-800 text-slate-300'
              }`}
            >
              {nav.label}
            </button>
          ))}
        </div>
      </header>

      <main className="flex-1 max-w-[1440px] w-full mx-auto px-6 py-5 space-y-4">
        <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2 pb-3 border-b border-slate-800/70">
          <div className="min-w-0">
            <h1 className="font-display text-xl font-semibold tracking-tight text-slate-50 text-balance">
              {activeActor.name}{' '}
              <span className="text-slate-400 font-mono text-base font-normal">
                ({activeActor.modelCode})
              </span>
            </h1>
            <p className="text-xs text-slate-400 mt-0.5 truncate">
              {activeActor.subtitle}
              {activeActor.expansion ? ` · ${EXPANSION_SHORT_MAP[activeActor.expansion as Exclude<ExpansionId, 'ALL'>] ?? activeActor.expansion}` : ''}
              {activeGlamourerProfile ? ` · Glamourer: ${activeGlamourerProfile.profileName}` : ''}
            </p>
          </div>

          {bannerMessage && (
            <div className="text-xs text-emerald-400 font-medium whitespace-nowrap">
              {bannerMessage}
            </div>
          )}
        </div>

        {section === 'viewer' && (
          <div className="grid grid-cols-1 xl:grid-cols-12 gap-5 items-start">
            {/* Left Sidebar: Integrated NPC, Demi-Human & Boss Directory */}
            <aside className="xl:col-span-4 bg-[#111827] border border-slate-800 rounded-lg overflow-hidden flex flex-col">
              <div className="px-4 py-3 border-b border-slate-800 flex items-center justify-between gap-2 bg-[#0E1420]">
                <div>
                  <h2 className="text-xs font-semibold text-slate-100">NPC &amp; Model Directory</h2>
                  <p className="text-[11px] text-slate-400 tabular-nums">
                    {filteredActors.length} of {allActorModels.length} models
                  </p>
                </div>
                <button
                  type="button"
                  onClick={handleReloadDatabase}
                  className="inline-flex items-center gap-1 px-2.5 py-1 text-[11px] font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
                >
                  <RefreshCw className="w-3 h-3" />
                  <span>Reload DB</span>
                </button>
              </div>

              <div className="p-3.5 space-y-3 border-b border-slate-800/80">
                <div className="relative">
                  <Search className="w-3.5 h-3.5 text-slate-400 absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
                  <input
                    type="text"
                    value={npcSearchQuery}
                    onChange={(e) => setNpcSearchQuery(e.target.value)}
                    placeholder="Search Bosses, Demi-Humans, Scions, IDs..."
                    className="w-full bg-[#0B0F17] border border-slate-700 rounded-md pl-8 pr-3 py-1.5 text-xs text-slate-100 placeholder:text-slate-500 focus:outline-none focus:border-blue-500"
                  />
                </div>

                <div>
                  <label htmlFor="npc-expansion-select" className="block text-[11px] text-slate-400 mb-1">
                    Expansion
                  </label>
                  <select
                    id="npc-expansion-select"
                    value={npcExpansionFilter}
                    onChange={(e) => setNpcExpansionFilter(e.target.value as ExpansionId)}
                    className="w-full bg-[#0B0F17] border border-slate-700 rounded px-2.5 py-1.5 text-xs text-slate-100 focus:outline-none focus:border-blue-500"
                  >
                    {EXPANSION_OPTIONS.map((opt) => (
                      <option key={opt.id} value={opt.id}>
                        {opt.label}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="grid grid-cols-4 gap-1 bg-[#0B0F17] p-1 border border-slate-800 rounded-md text-[11px]">
                  {(
                    [
                      {id: 'ALL', label: 'All'},
                      {id: 'Boss', label: 'Boss'},
                      {id: 'Demi-Human', label: 'Demi'},
                      {id: 'Normal NPC', label: 'NPCs'},
                    ] as const
                  ).map((cat) => (
                    <button
                      key={cat.id}
                      type="button"
                      onClick={() => setNpcCategoryFilter(cat.id)}
                      className={`py-1 rounded font-medium transition-colors whitespace-nowrap ${
                        npcCategoryFilter === cat.id
                          ? 'bg-blue-600 text-white'
                          : 'text-slate-400 hover:text-slate-200'
                      }`}
                    >
                      {cat.label}
                    </button>
                  ))}
                </div>
              </div>

              <div className="max-h-[600px] overflow-y-auto divide-y divide-slate-800/70">
                {filteredActors.map((actor) => {
                  const selected = actor.id === activeActor.id;
                  const glamMatch = findMatchingGlamourerProfile(actor);
                  const hasSmallclothes = Boolean(
                    injectedBoneActorIds[actor.id] || bodyModStatuses[actor.id]?.overwroteSkinAndSections,
                  );
                  const expLabel = actor.expansion ? EXPANSION_SHORT_MAP[actor.expansion] : null;

                  return (
                    <button
                      key={actor.id}
                      type="button"
                      onClick={() => handleSelectActorFromDirectory(actor)}
                      className={`w-full text-left px-3.5 py-2.5 transition-colors block ${
                        selected
                          ? 'bg-[#162032] border-l-2 border-l-blue-500'
                          : 'hover:bg-slate-800/40'
                      }`}
                    >
                      <div className="flex items-center justify-between gap-2">
                        <span className={`text-xs font-medium truncate ${selected ? 'text-white' : 'text-slate-200'}`}>
                          {actor.name}
                        </span>
                        <span className="text-[11px] font-mono text-slate-400 tabular-nums shrink-0">
                          {actor.modelCode}
                        </span>
                      </div>
                      <div className="flex items-center justify-between gap-2 mt-0.5 text-[11px] text-slate-400">
                        <span className="truncate">
                          {actor.actorCategory ?? 'Boss'}
                          {expLabel ? ` · ${expLabel}` : ''}
                        </span>
                        <span className="shrink-0">
                          {glamMatch ? (
                            <span className="text-emerald-400 font-medium">Glamourer</span>
                          ) : hasSmallclothes ? (
                            <span className="text-sky-400">Smallclothes</span>
                          ) : null}
                        </span>
                      </div>
                    </button>
                  );
                })}

                {filteredActors.length === 0 && (
                  <div className="p-6 text-center text-xs text-slate-500">
                    No Bosses, Demi-Humans, or NPCs match your search or expansion filter.
                  </div>
                )}
              </div>
            </aside>

            {/* Right Main Viewport */}
            <div className="xl:col-span-8">
              <RigViewport
                boss={activeActor}
                rules={activeRules}
                selectedBoneName={selectedBoneName}
                onSelectBone={setSelectedBoneName}
                bodyModId={bodyModId}
                onChangeBodyMod={handleChangeBodyMod}
                clothVisibility={clothVisibility}
                onChangeClothVisibility={setClothVisibility}
                bodyModStatus={bodyModStatuses[activeActor.id] ?? null}
                externalSkinTex={importedSkinByActor[activeActor.id] ?? null}
                externalModAssets={importedAssetsByActor[activeActor.id] ?? null}
                humanBaseCode={humanBaseCode}
                activeGlamourerProfile={activeGlamourerProfile}
                hasInjectedBones={Boolean(injectedBoneActorIds[activeActor.id])}
              />
            </div>
          </div>
        )}

        {section === 'importer' && (
          <ModImportPanel
            boss={activeActor}
            activeRules={activeRules}
            humanBaseCode={humanBaseCode}
            onChangeHumanBaseCode={setHumanBaseCode}
            autoApplyPenumbraSwap={autoApplyPenumbraSwap}
            onToggleAutoApplyPenumbraSwap={setAutoApplyPenumbraSwap}
            autoApplyGlamourerMorph={autoApplyGlamourerMorph}
            onToggleAutoApplyGlamourerMorph={setAutoApplyGlamourerMorph}
            onTriggerLiveHumanSwap={(msg) => {
              setInjectedBoneActorIds((prev) => ({...prev, [activeActor.id]: true}));
              setBodyModStatuses((prev) => {
                const cur = prev[activeActor.id];
                return {
                  ...prev,
                  [activeActor.id]: {
                    actorId: activeActor.id,
                    subjectName: activeActor.name,
                    bodyModName: cur?.bodyModName ?? `Human Base (${humanBaseCode})`,
                    presetId: cur?.presetId ?? bodyModId,
                    isDemiHuman: isActiveDemiHuman,
                    humanBaseCode,
                    collectionName: 'Default',
                    penumbraRecognizedAsHuman: true,
                    glamourerHumanActive: true,
                    importedBoneCount: activeRules.length,
                    overwroteSkinAndSections: true,
                  },
                };
              });
              setBannerMessage(`${msg} Applied b0001 skin & Smallclothes (e0000).`);
            }}
            onRevertHumanSwap={() => {
              setInjectedBoneActorIds((prev) => {
                if (!prev[activeActor.id]) return prev;
                const next = {...prev};
                delete next[activeActor.id];
                return next;
              });
              setBodyModStatuses((prev) => {
                const cur = prev[activeActor.id];
                if (!cur) return prev;
                return {
                  ...prev,
                  [activeActor.id]: {
                    ...cur,
                    penumbraRecognizedAsHuman: false,
                    glamourerHumanActive: false,
                    overwroteSkinAndSections: false,
                    collectionName: 'Native',
                  },
                };
              });
              setBannerMessage(`Reverted ${activeActor.name} back to native rig.`);
            }}
            onImportRules={handleAddOrMergeRules}
            onSelectBodyMod={setBodyModId}
            onOpenViewer={() => setSection('viewer')}
            bodyModStatus={bodyModStatuses[activeActor.id] ?? null}
          />
        )}

        {section === 'glamourer' && (
          <GlamourerNpcPanel
            activeActor={activeActor}
            allActors={allActorModels}
            humanBaseCode={humanBaseCode}
            profiles={glamourerProfiles}
            onSaveProfile={handleSaveGlamourerProfile}
            onDeleteProfile={handleDeleteGlamourerProfile}
            onToggleAutoApply={handleToggleGlamourerAutoApply}
            onImportProfiles={handleImportGlamourerProfiles}
            onOpenViewer={() => setSection('viewer')}
            onNotify={setBannerMessage}
          />
        )}

        {section === 'files' && (
          <DevPluginFilesPanel onDownloadBundle={() => void handleDownloadDevPlugin()} />
        )}
      </main>
    </div>
  );
}
