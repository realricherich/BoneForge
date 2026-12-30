import {useEffect, useMemo, useRef, useState} from 'react';
import {
  Check,
  Copy,
  Download,
  FileUp,
  FolderOpen,
  Plus,
  Search,
  ShieldCheck,
  Trash2,
} from 'lucide-react';
import {HUMAN_BASE_TARGETS} from '../data/demihumans';
import {
  extractGlamourerModsFromJson,
  SAVED_GLAMOURER_DESIGNS,
  type SavedGlamourerDesign,
} from '../data/glamourerDesigns';
import type {BossNpcModel, GlamourerNpcProfile} from '../types/boneforge';
import {InfoTooltip} from './InfoTooltip';

interface GlamourerNpcPanelProps {
  activeActor: BossNpcModel;
  allActors: BossNpcModel[];
  humanBaseCode: string;
  profiles: GlamourerNpcProfile[];
  onSaveProfile: (profile: GlamourerNpcProfile) => {overwrote: boolean};
  onDeleteProfile: (id: string) => void;
  onToggleAutoApply: (id: string, autoApply: boolean) => void;
  onImportProfiles: (incoming: GlamourerNpcProfile[]) => void;
  onOpenViewer?: () => void;
  onNotify: (msg: string) => void;
}

interface DecodedDesignInfo {
  valid: boolean;
  summary: string;
  formatLabel: string;
  designName: string | null;
  equipmentSlots: number;
  hasCustomize: boolean;
  hasParameters: boolean;
  mods: string[];
  sanitizedPreviewJson: string | null;
}

function cleanActorBaseName(name: string): string {
  const paren = name.indexOf('(');
  const slash = name.indexOf('/');
  let end = name.length;
  if (paren > 0) end = Math.min(end, paren);
  if (slash > 0) end = Math.min(end, slash);
  return name.slice(0, end).trim();
}

function makeProfileId(): string {
  return Math.random().toString(36).slice(2, 10);
}

async function decompressGzip(bytes: Uint8Array): Promise<string> {
  if (typeof DecompressionStream === 'undefined') {
    throw new Error('Browser DecompressionStream is unavailable for GZip Base64 strings.');
  }
  const copy = new Uint8Array(bytes.byteLength);
  copy.set(bytes);
  const stream = new Blob([copy]).stream().pipeThrough(new DecompressionStream('gzip'));
  return await new Response(stream).text();
}

async function decodeGlamourerDesign(
  rawInput: string,
  preserveBonesAndAnimations: boolean,
  forceHumanModelId: boolean,
): Promise<DecodedDesignInfo> {
  const trimmed = rawInput.trim();
  if (!trimmed) {
    return {
      valid: false,
      summary: 'Pick a saved Glamourer design on the right, or open Manual Override to paste custom JSON/Base64.',
      formatLabel: 'Empty',
      designName: null,
      equipmentSlots: 0,
      hasCustomize: false,
      hasParameters: false,
      mods: [],
      sanitizedPreviewJson: null,
    };
  }

  try {
    let parsedObj: Record<string, unknown>;
    let formatLabel = 'JSON';

    if (trimmed.startsWith('{')) {
      parsedObj = JSON.parse(trimmed) as Record<string, unknown>;
    } else {
      const binary = atob(trimmed);
      const bytes = new Uint8Array(binary.length);
      for (let i = 0; i < binary.length; i++) {
        bytes[i] = binary.charCodeAt(i);
      }

      if (bytes.length === 0) {
        throw new Error('Base64 payload is empty.');
      }

      if (bytes[0] === 0x7b) {
        formatLabel = 'Base64 JSON';
        parsedObj = JSON.parse(new TextDecoder().decode(bytes)) as Record<string, unknown>;
      } else if (bytes.length >= 2 && bytes[0] === 0x1f && bytes[1] === 0x8b) {
        formatLabel = 'Base64 GZip';
        const jsonText = await decompressGzip(bytes);
        parsedObj = JSON.parse(jsonText) as Record<string, unknown>;
      } else if (bytes.length >= 3 && bytes[1] === 0x1f && bytes[2] === 0x8b) {
        formatLabel = `Glamourer v${bytes[0]} Base64`;
        const jsonText = await decompressGzip(bytes.subarray(1));
        parsedObj = JSON.parse(jsonText) as Record<string, unknown>;
      } else {
        throw new Error('Unrecognized payload (expected Glamourer JSON or Base64 share string).');
      }
    }

    const designName = typeof parsedObj.Name === 'string' && parsedObj.Name.trim() ? parsedObj.Name.trim() : null;
    const eq =
      parsedObj.Equipment && typeof parsedObj.Equipment === 'object'
        ? (parsedObj.Equipment as Record<string, unknown>)
        : null;
    const cust =
      parsedObj.Customize && typeof parsedObj.Customize === 'object'
        ? ({...(parsedObj.Customize as Record<string, unknown>)})
        : null;
    const params =
      parsedObj.Parameters && typeof parsedObj.Parameters === 'object'
        ? (parsedObj.Parameters as Record<string, unknown>)
        : null;

    const equipmentSlots = eq ? Object.keys(eq).length : 0;
    const hasCustomize = Boolean(cust && Object.keys(cust).length > 0);
    const hasParameters = Boolean(params && Object.keys(params).length > 0);
    const mods = extractGlamourerModsFromJson(JSON.stringify(parsedObj));

    const previewObj: Record<string, unknown> = {...parsedObj};
    if (preserveBonesAndAnimations) {
      delete previewObj.Parameters;
    }
    if (forceHumanModelId && cust) {
      cust.ModelId = 0;
      previewObj.Customize = cust;
    }

    const parts: string[] = [];
    if (equipmentSlots > 0) parts.push(`${equipmentSlots} gear slots`);
    if (hasCustomize) parts.push('Customize');
    if (mods.length > 0) parts.push(`${mods.length} mod(s)`);
    if (hasParameters) {
      parts.push(
        preserveBonesAndAnimations
          ? 'Parameters stripped to protect bones'
          : 'Parameters active',
      );
    }

    return {
      valid: true,
      summary: `Ready (${formatLabel})${designName ? ` · ${designName}` : ''} — ${parts.join(' · ') || 'Empty template'}`,
      formatLabel,
      designName,
      equipmentSlots,
      hasCustomize,
      hasParameters,
      mods,
      sanitizedPreviewJson: JSON.stringify(previewObj, null, 2),
    };
  } catch (err) {
    return {
      valid: false,
      summary: err instanceof Error ? `Invalid design: ${err.message}` : 'Failed to parse Glamourer design.',
      formatLabel: 'Error',
      designName: null,
      equipmentSlots: 0,
      hasCustomize: false,
      hasParameters: false,
      mods: [],
      sanitizedPreviewJson: null,
    };
  }
}

export function GlamourerNpcPanel({
  activeActor,
  allActors,
  humanBaseCode,
  profiles,
  onSaveProfile,
  onDeleteProfile,
  onToggleAutoApply,
  onImportProfiles,
  onOpenViewer,
  onNotify,
}: GlamourerNpcPanelProps) {
  const [editingId, setEditingId] = useState<string>('');
  const [profileName, setProfileName] = useState<string>(() => cleanActorBaseName(activeActor.name));
  const [actorNamePattern, setActorNamePattern] = useState<string>(() => cleanActorBaseName(activeActor.name));
  const [modelId, setModelId] = useState<number>(() => activeActor.modelId ?? 0);
  const [designData, setDesignData] = useState<string>(() => SAVED_GLAMOURER_DESIGNS[0]?.designJson ?? '');
  const [selectedDesignId, setSelectedDesignId] = useState<string>(SAVED_GLAMOURER_DESIGNS[0]?.identifier ?? '');
  const [autoApply, setAutoApply] = useState<boolean>(true);
  const [applyEquipment, setApplyEquipment] = useState<boolean>(true);
  const [applyCustomization, setApplyCustomization] = useState<boolean>(true);
  const [preserveBonesAndAnimations, setPreserveBonesAndAnimations] = useState<boolean>(true);
  const [cutsceneSafeMode, setCutsceneSafeMode] = useState<boolean>(true);
  const [forceHumanModelIdForDemiHuman, setForceHumanModelIdForDemiHuman] = useState<boolean>(true);

  const [savedDesigns, setSavedDesigns] = useState<SavedGlamourerDesign[]>(() => SAVED_GLAMOURER_DESIGNS);
  const [designSearchQuery, setDesignSearchQuery] = useState<string>('');
  const [npcFilterQuery, setNpcFilterQuery] = useState<string>('');
  const [savedSearchQuery, setSavedSearchQuery] = useState<string>('');
  const [showSanitizedPreview, setShowSanitizedPreview] = useState<boolean>(false);
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [decodedInfo, setDecodedInfo] = useState<DecodedDesignInfo>({
    valid: false,
    summary: '',
    formatLabel: 'JSON',
    designName: null,
    equipmentSlots: 0,
    hasCustomize: false,
    hasParameters: false,
    mods: [],
    sanitizedPreviewJson: null,
  });

  const profileFileInputRef = useRef<HTMLInputElement | null>(null);
  const designFolderInputRef = useRef<HTMLInputElement | null>(null);

  useEffect(() => {
    const clean = cleanActorBaseName(activeActor.name);
    const matching = profiles.find(
      (p) =>
        (activeActor.modelId > 0 && p.modelId === activeActor.modelId) ||
        (clean && p.actorNamePattern.toLowerCase() === clean.toLowerCase()),
    );
    if (matching) {
      setEditingId(matching.id);
      setProfileName(matching.profileName);
      setActorNamePattern(matching.actorNamePattern);
      setModelId(matching.modelId);
      setDesignData(matching.designData);
      setAutoApply(matching.autoApply);
      setApplyEquipment(matching.applyEquipment);
      setApplyCustomization(matching.applyCustomization);
      setPreserveBonesAndAnimations(matching.preserveBonesAndAnimations);
      setCutsceneSafeMode(matching.cutsceneSafeMode);
      setForceHumanModelIdForDemiHuman(matching.forceHumanModelIdForDemiHuman);
    } else {
      setEditingId('');
      setProfileName(clean);
      setActorNamePattern(clean);
      setModelId(activeActor.modelId ?? 0);
    }
  }, [activeActor.id, activeActor.name, activeActor.modelId, profiles]);

  useEffect(() => {
    let cancelled = false;
    void decodeGlamourerDesign(
      designData,
      preserveBonesAndAnimations,
      forceHumanModelIdForDemiHuman,
    ).then((info) => {
      if (!cancelled) setDecodedInfo(info);
    });
    return () => {
      cancelled = true;
    };
  }, [designData, preserveBonesAndAnimations, forceHumanModelIdForDemiHuman]);

  const filteredNpcs = useMemo(() => {
    const q = npcFilterQuery.trim().toLowerCase();
    if (!q) return allActors.slice(0, 60);
    return allActors
      .filter(
        (a) =>
          a.name.toLowerCase().includes(q) ||
          a.modelCode.toLowerCase().includes(q) ||
          String(a.modelId).includes(q),
      )
      .slice(0, 60);
  }, [allActors, npcFilterQuery]);

  const filteredDesigns = useMemo(() => {
    const q = designSearchQuery.trim().toLowerCase();
    if (!q) return savedDesigns;
    return savedDesigns.filter(
      (d) =>
        d.name.toLowerCase().includes(q) ||
        d.tags.some((t) => t.toLowerCase().includes(q)) ||
        d.mods.some((m) => m.toLowerCase().includes(q)) ||
        d.summary.toLowerCase().includes(q),
    );
  }, [savedDesigns, designSearchQuery]);

  const filteredProfiles = useMemo(() => {
    const q = savedSearchQuery.trim().toLowerCase();
    if (!q) return profiles;
    return profiles.filter(
      (p) =>
        p.profileName.toLowerCase().includes(q) ||
        p.actorNamePattern.toLowerCase().includes(q) ||
        String(p.modelId).includes(q),
    );
  }, [profiles, savedSearchQuery]);

  const loadProfileIntoEditor = (p: GlamourerNpcProfile) => {
    setEditingId(p.id);
    setProfileName(p.profileName);
    setActorNamePattern(p.actorNamePattern);
    setModelId(p.modelId);
    setDesignData(p.designData);
    setAutoApply(p.autoApply);
    setApplyEquipment(p.applyEquipment);
    setApplyCustomization(p.applyCustomization);
    setPreserveBonesAndAnimations(p.preserveBonesAndAnimations);
    setCutsceneSafeMode(p.cutsceneSafeMode);
    setForceHumanModelIdForDemiHuman(p.forceHumanModelIdForDemiHuman);
  };

  const selectTargetNpc = (actor: BossNpcModel) => {
    const clean = cleanActorBaseName(actor.name);
    const matchingSaved = profiles.find(
      (p) =>
        (actor.modelId > 0 && p.modelId === actor.modelId) ||
        (clean && p.actorNamePattern.toLowerCase() === clean.toLowerCase()),
    );
    if (matchingSaved) {
      loadProfileIntoEditor(matchingSaved);
      onNotify(`Loaded saved Glamourer profile for ${clean}.`);
      return;
    }
    setEditingId('');
    setProfileName(clean);
    setActorNamePattern(clean);
    setModelId(actor.modelId ?? 0);
  };

  const handleSaveOrOverwrite = (overrideDesign?: SavedGlamourerDesign, openInViewer = false) => {
    const rawDesign = (overrideDesign?.designJson ?? designData).trim();
    const cleanPattern = actorNamePattern.trim();
    const numericModelId = Math.max(0, Number(modelId) || 0);
    if (!cleanPattern && numericModelId <= 0) {
      onNotify('Enter an NPC Name Match or ModelChara ID before saving.');
      return;
    }
    if (!rawDesign) {
      onNotify('Pick a Glamourer design first.');
      return;
    }

    const nowIso = new Date().toISOString();
    const normalizedPattern = cleanPattern.toLowerCase();
    const existing = profiles.find(
      (p) =>
        (editingId && p.id === editingId) ||
        (normalizedPattern && p.actorNamePattern.toLowerCase() === normalizedPattern) ||
        (numericModelId > 0 && p.modelId === numericModelId),
    );

    const nextProfile: GlamourerNpcProfile = {
      id: existing?.id ?? (editingId || makeProfileId()),
      profileName: profileName.trim() || cleanPattern || `NPC_${numericModelId}`,
      actorNamePattern: cleanPattern,
      modelId: numericModelId,
      designData: rawDesign,
      autoApply,
      applyEquipment,
      applyCustomization,
      preserveBonesAndAnimations,
      cutsceneSafeMode,
      forceHumanModelIdForDemiHuman,
      updatedAt: nowIso,
    };

    const {overwrote} = onSaveProfile(nextProfile);
    setEditingId(nextProfile.id);
    onNotify(
      overwrote
        ? `Overwrote Glamourer profile for ${nextProfile.profileName} (live in Model Viewer).`
        : `Saved & applied Glamourer profile for ${nextProfile.profileName} in Model Viewer.`,
    );
    if (openInViewer) {
      onOpenViewer?.();
    }
  };

  const handleImportGlamourerDesignFiles = async (files: FileList | null) => {
    if (!files || files.length === 0) return;
    const imported: SavedGlamourerDesign[] = [];
    for (const file of Array.from(files)) {
      if (!file.name.toLowerCase().endsWith('.json')) continue;
      try {
        const text = await file.text();
        const obj = JSON.parse(text) as Record<string, unknown>;
        const name =
          typeof obj.Name === 'string' && obj.Name.trim()
            ? obj.Name.trim()
            : file.name.replace(/\.json$/i, '');
        const baseIdentifier =
          typeof obj.Identifier === 'string' && obj.Identifier.trim()
            ? obj.Identifier.trim()
            : file.name.replace(/\.json$/i, '');
        let identifier = baseIdentifier;
        let dupSuffix = 2;
        while (imported.some((item) => item.identifier === identifier)) {
          identifier = `${baseIdentifier}~${dupSuffix}`;
          dupSuffix += 1;
        }
        const tags = Array.isArray(obj.Tags) ? obj.Tags.map((t) => String(t)) : [];
        const mods = extractGlamourerModsFromJson(text);
        const eqCount =
          obj.Equipment && typeof obj.Equipment === 'object'
            ? Object.keys(obj.Equipment as Record<string, unknown>).length
            : 0;
        imported.push({
          identifier,
          name,
          tags,
          mods,
          summary: `${eqCount} equipment slots${mods.length > 0 ? ` · ${mods.length} mod(s)` : ''}`,
          designJson: text,
        });
      } catch {
        // Ignore non-design JSON files cleanly
      }
    }
    if (imported.length === 0) {
      onNotify('No valid Glamourer design .json files found in selection.');
      return;
    }
    setSavedDesigns((prev) => {
      const merged = [...imported];
      for (const cur of prev) {
        if (!merged.some((m) => m.identifier === cur.identifier)) merged.push(cur);
      }
      return merged;
    });
    setDesignData(imported[0].designJson);
    setSelectedDesignId(imported[0].identifier);
    onNotify(`Populated ${imported.length} saved Glamourer design(s) from local files.`);
  };

  const handleExportPluginConfigJson = () => {
    const payload = profiles.map((p) => ({
      Id: p.id,
      ProfileName: p.profileName,
      ActorNamePattern: p.actorNamePattern,
      ModelId: p.modelId,
      DesignData: p.designData,
      AutoApply: p.autoApply,
      ApplyEquipment: p.applyEquipment,
      ApplyCustomization: p.applyCustomization,
      PreserveBonesAndAnimations: p.preserveBonesAndAnimations,
      CutsceneSafeMode: p.cutsceneSafeMode,
      ForceHumanModelIdForDemiHuman: p.forceHumanModelIdForDemiHuman,
      UpdatedAt: p.updatedAt,
    }));
    const blob = new Blob([JSON.stringify({GlamourerProfiles: payload}, null, 2)], {
      type: 'application/json',
    });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = 'BoneForge-GlamourerProfiles.json';
    a.click();
    URL.revokeObjectURL(url);
    onNotify(`Exported ${profiles.length} Glamourer NPC profile(s) for BoneForge plugin config.`);
  };

  const handleImportProfilesFile = async (file: File) => {
    try {
      const text = await file.text();
      const parsed = JSON.parse(text) as Record<string, unknown> | unknown[];
      const rawArray = Array.isArray(parsed)
        ? parsed
        : Array.isArray((parsed as {GlamourerProfiles?: unknown[]}).GlamourerProfiles)
          ? (parsed as {GlamourerProfiles: unknown[]}).GlamourerProfiles
          : [];

      if (rawArray.length === 0) {
        onNotify('No GlamourerProfiles entries found in imported JSON.');
        return;
      }

      const seenIds = new Set<string>();
      const normalized: GlamourerNpcProfile[] = rawArray
        .map((item) => {
          const r = item as Record<string, unknown>;
          let id = String(r.id ?? r.Id ?? makeProfileId()).trim() || makeProfileId();
          while (seenIds.has(id)) {
            id = makeProfileId();
          }
          seenIds.add(id);
          return {
            id,
            profileName: String(r.profileName ?? r.ProfileName ?? r.actorNamePattern ?? r.ActorNamePattern ?? 'Imported NPC'),
            actorNamePattern: String(r.actorNamePattern ?? r.ActorNamePattern ?? ''),
            modelId: Number(r.modelId ?? r.ModelId ?? 0) || 0,
            designData: String(r.designData ?? r.DesignData ?? ''),
            autoApply: Boolean(r.autoApply ?? r.AutoApply ?? true),
            applyEquipment: Boolean(r.applyEquipment ?? r.ApplyEquipment ?? true),
            applyCustomization: Boolean(r.applyCustomization ?? r.ApplyCustomization ?? true),
            preserveBonesAndAnimations: Boolean(r.preserveBonesAndAnimations ?? r.PreserveBonesAndAnimations ?? true),
            cutsceneSafeMode: Boolean(r.cutsceneSafeMode ?? r.CutsceneSafeMode ?? true),
            forceHumanModelIdForDemiHuman: Boolean(r.forceHumanModelIdForDemiHuman ?? r.ForceHumanModelIdForDemiHuman ?? true),
            updatedAt: String(r.updatedAt ?? r.UpdatedAt ?? new Date().toISOString()),
          };
        })
        .filter((p) => p.actorNamePattern || p.modelId > 0);

      onImportProfiles(normalized);
      onNotify(`Imported ${normalized.length} Glamourer NPC profile(s).`);
    } catch (err) {
      onNotify(err instanceof Error ? `Import failed: ${err.message}` : 'Import failed.');
    }
  };

  return (
    <div className="grid grid-cols-1 xl:grid-cols-12 gap-5 items-start">
      {/* Left Column: Pick NPC + Auto-Populated Glamourer Design Chooser */}
      <section className="xl:col-span-7 bg-[#111827] border border-slate-800 rounded-lg p-5 space-y-5">
        <div className="flex flex-wrap items-start justify-between gap-4 border-b border-slate-800 pb-4">
          <div>
            <div className="flex items-center gap-2">
              <h2 className="text-base font-semibold text-slate-50">
                Glamourer NPC Profile Injector
              </h2>
              <InfoTooltip
                title="Direct NPC & Demi-Human Glamourer Injection"
                text="Pick any saved Glamourer design directly to overwrite an NPC or Demi-Human while preserving bones, animations, and cutscenes. Active profiles immediately update the 3D Model Viewer with equipped gear, Customize race/skin, and mods."
              />
            </div>
            <p className="text-xs text-slate-400 mt-1">
              Target any NPC or Demi-Human by picking a saved Glamourer design—live preview updates in the Model Viewer.
            </p>
          </div>

          <button
            type="button"
            onClick={() => selectTargetNpc(activeActor)}
            className="px-3 py-1.5 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap shrink-0"
          >
            Target Active ({cleanActorBaseName(activeActor.name)})
          </button>
        </div>

        {/* NPC Picker */}
        <div className="space-y-2">
          <div className="flex items-center justify-between gap-3">
            <label className="text-xs font-medium text-slate-300">
              1. Pick Target NPC or Demi-Human
            </label>
            <span className="text-xs text-slate-400 tabular-nums">
              {filteredNpcs.length} shown · Base {humanBaseCode}
            </span>
          </div>
          <div className="relative">
            <Search className="w-3.5 h-3.5 text-slate-400 absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              type="text"
              value={npcFilterQuery}
              onChange={(e) => setNpcFilterQuery(e.target.value)}
              placeholder="Filter Bosses, Demi-Humans & Normal NPCs (e.g. Meteion, Gaia, Y'shtola, Titania)..."
              className="w-full bg-[#0B0F17] border border-slate-700 rounded-md pl-8 pr-3 py-2 text-xs text-slate-100 placeholder:text-slate-500 focus:outline-none focus:border-blue-500"
            />
          </div>
          <div className="max-h-32 overflow-y-auto border border-slate-800 rounded-md bg-[#0B0F17] divide-y divide-slate-800/70">
            {filteredNpcs.map((actor) => {
              const clean = cleanActorBaseName(actor.name);
              const isMatched =
                actorNamePattern.trim().toLowerCase() === clean.toLowerCase();
              const hasSaved = profiles.some(
                (p) =>
                  (actor.modelId > 0 && p.modelId === actor.modelId) ||
                  p.actorNamePattern.toLowerCase() === clean.toLowerCase(),
              );
              return (
                <button
                  key={actor.id}
                  type="button"
                  onClick={() => selectTargetNpc(actor)}
                  className={`w-full px-3 py-2 text-left flex items-center justify-between gap-3 text-xs transition-colors ${
                    isMatched ? 'bg-blue-600/15 text-slate-50' : 'hover:bg-slate-800/50 text-slate-300'
                  }`}
                >
                  <span className="font-medium truncate">{actor.name}</span>
                  <span className="text-[11px] text-slate-400 font-mono tabular-nums whitespace-nowrap shrink-0">
                    {actor.modelCode}
                    {actor.expansion ? ` · ${actor.expansion}` : ''}
                    {hasSaved ? ' · Saved Profile' : ''}
                  </span>
                </button>
              );
            })}
          </div>
        </div>

        {/* Target Identifiers */}
        <div className="grid grid-cols-1 md:grid-cols-3 gap-3">
          <div>
            <label className="block text-xs font-medium text-slate-300 mb-1">
              Profile Name
            </label>
            <input
              type="text"
              value={profileName}
              onChange={(e) => setProfileName(e.target.value)}
              className="w-full bg-[#0B0F17] border border-slate-700 rounded-md px-3 py-2 text-xs text-slate-100 focus:outline-none focus:border-blue-500"
            />
          </div>
          <div>
            <label className="block text-xs font-medium text-slate-300 mb-1">
              NPC Name Match
            </label>
            <input
              type="text"
              value={actorNamePattern}
              onChange={(e) => setActorNamePattern(e.target.value)}
              className="w-full bg-[#0B0F17] border border-slate-700 rounded-md px-3 py-2 text-xs text-slate-100 focus:outline-none focus:border-blue-500"
            />
          </div>
          <div>
            <label className="block text-xs font-medium text-slate-300 mb-1">
              ModelChara ID (0 = name)
            </label>
            <input
              type="number"
              min={0}
              value={modelId}
              onChange={(e) => setModelId(Math.max(0, Number(e.target.value) || 0))}
              className="w-full bg-[#0B0F17] border border-slate-700 rounded-md px-3 py-2 text-xs font-mono tabular-nums text-slate-100 focus:outline-none focus:border-blue-500"
            />
          </div>
        </div>

        {/* Auto-Populated Glamourer Saved Designs Picker */}
        <div className="space-y-2.5">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <label className="text-xs font-medium text-slate-300">
              2. Pick Saved Glamourer Design
            </label>
            <div className="flex items-center gap-2">
              <input
                ref={designFolderInputRef}
                type="file"
                multiple
                accept=".json,application/json"
                className="hidden"
                onChange={(e) => {
                  void handleImportGlamourerDesignFiles(e.target.files);
                  e.target.value = '';
                }}
              />
              <button
                type="button"
                onClick={() => designFolderInputRef.current?.click()}
                className="inline-flex items-center gap-1.5 px-2.5 py-1 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
              >
                <FolderOpen className="w-3.5 h-3.5 text-blue-400" />
                <span>Load Local Glamourer Designs (.json)</span>
              </button>
              <button
                type="button"
                onClick={() => setShowSanitizedPreview((v) => !v)}
                disabled={!decodedInfo.valid}
                className="px-2.5 py-1 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 disabled:opacity-40 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
              >
                {showSanitizedPreview ? 'Hide Sanitized JSON' : 'Inspect Payload'}
              </button>
            </div>
          </div>

          <div className="relative">
            <Search className="w-3.5 h-3.5 text-slate-400 absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              type="text"
              value={designSearchQuery}
              onChange={(e) => setDesignSearchQuery(e.target.value)}
              placeholder="Search saved designs by name, mod (Bibo+, YAS, TBSE), or tag..."
              className="w-full bg-[#0B0F17] border border-slate-700 rounded-md pl-8 pr-3 py-2 text-xs text-slate-100 placeholder:text-slate-500 focus:outline-none focus:border-blue-500"
            />
          </div>

          <div className="max-h-56 overflow-y-auto border border-slate-800 rounded-md bg-[#0B0F17] divide-y divide-slate-800/70">
            {filteredDesigns.map((d) => {
              const selected = selectedDesignId === d.identifier || designData.trim() === d.designJson.trim();
              return (
                <div
                  key={d.identifier}
                  className={`px-3 py-2.5 flex items-center justify-between gap-3 transition-colors ${
                    selected ? 'bg-blue-600/15' : 'hover:bg-slate-800/40'
                  }`}
                >
                  <button
                    type="button"
                    onClick={() => {
                      setSelectedDesignId(d.identifier);
                      setDesignData(d.designJson);
                    }}
                    className="min-w-0 flex-1 text-left"
                  >
                    <div className="text-xs font-semibold text-slate-100 truncate">
                      {d.name}
                    </div>
                    <div className="text-[11px] text-slate-400 truncate mt-0.5">
                      <span>{d.summary}</span>
                      {d.mods.length > 0 && (
                        <>
                          <span aria-hidden="true"> · </span>
                          <span className="text-blue-300">Mods: {d.mods.join(', ')}</span>
                        </>
                      )}
                    </div>
                  </button>

                  <div className="flex items-center gap-1.5 shrink-0">
                    <button
                      type="button"
                      onClick={() => {
                        setSelectedDesignId(d.identifier);
                        setDesignData(d.designJson);
                        handleSaveOrOverwrite(d, true);
                      }}
                      className="px-2.5 py-1 text-[11px] font-medium rounded bg-blue-600 hover:bg-blue-500 text-white transition-colors whitespace-nowrap"
                    >
                      Pick &amp; Preview
                    </button>
                  </div>
                </div>
              );
            })}
          </div>

          <div
            className={`flex items-center gap-2 text-xs ${
              decodedInfo.valid ? 'text-emerald-400' : 'text-amber-300'
            }`}
          >
            <ShieldCheck className="w-4 h-4 shrink-0" />
            <span className="truncate">{decodedInfo.summary}</span>
          </div>

          {showSanitizedPreview && decodedInfo.sanitizedPreviewJson && (
            <pre className="max-h-40 overflow-auto bg-[#0B0F17] border border-slate-800 rounded-md p-3 text-[11px] font-mono text-slate-300">
              {decodedInfo.sanitizedPreviewJson}
            </pre>
          )}

          {/* Collapsible Manual Override */}
          <details className="border border-slate-800 rounded-md bg-[#0B0F17] px-3 py-2">
            <summary className="text-xs font-medium text-slate-400 cursor-pointer select-none hover:text-slate-200">
              Manual Override (Paste Custom Base64 Share String or JSON)
            </summary>
            <textarea
              rows={4}
              value={designData}
              onChange={(e) => {
                setSelectedDesignId('');
                setDesignData(e.target.value);
              }}
              placeholder="Paste a Glamourer export string or JSON here if overriding manually..."
              className="mt-2 w-full bg-[#111827] border border-slate-700 rounded-md px-3 py-2 text-xs font-mono text-slate-100 placeholder:text-slate-500 focus:outline-none focus:border-blue-500"
            />
          </details>
        </div>

        {/* Preservation Controls */}
        <div className="border-t border-slate-800 pt-4 space-y-3">
          <div className="text-xs font-medium text-slate-300">
            Injection &amp; Preservation Options
          </div>
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-2.5 text-xs text-slate-200">
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={autoApply}
                onChange={(e) => setAutoApply(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Auto-Apply on Spawn / Cutscene</span>
            </label>
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={preserveBonesAndAnimations}
                onChange={(e) => setPreserveBonesAndAnimations(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Preserve Bones &amp; Animations</span>
            </label>
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={cutsceneSafeMode}
                onChange={(e) => setCutsceneSafeMode(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Cutscene-Safe Mode</span>
            </label>
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={forceHumanModelIdForDemiHuman}
                onChange={(e) => setForceHumanModelIdForDemiHuman(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Force Human ModelId = 0</span>
            </label>
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={applyEquipment}
                onChange={(e) => setApplyEquipment(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Apply Equipment &amp; Smallclothes</span>
            </label>
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={applyCustomization}
                onChange={(e) => setApplyCustomization(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Apply Customize Race &amp; Colors</span>
            </label>
          </div>
        </div>

        <div className="flex flex-wrap items-center justify-between gap-3 border-t border-slate-800 pt-4">
          <div className="flex items-center gap-2">
            <button
              type="button"
              onClick={() => handleSaveOrOverwrite(undefined, false)}
              className="inline-flex items-center gap-2 px-4 py-2 text-xs font-medium rounded-md bg-blue-600 hover:bg-blue-500 text-white transition-colors whitespace-nowrap shrink-0"
            >
              <Plus className="w-3.5 h-3.5" />
              <span>Save / Overwrite NPC Profile</span>
            </button>
            {onOpenViewer && (
              <button
                type="button"
                onClick={() => handleSaveOrOverwrite(undefined, true)}
                className="px-3.5 py-2 text-xs font-medium rounded-md bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-100 transition-colors whitespace-nowrap shrink-0"
              >
                Apply &amp; Open Model Viewer
              </button>
            )}
          </div>

          <button
            type="button"
            onClick={() => {
              setEditingId('');
              setSelectedDesignId('');
              setDesignData('');
            }}
            className="px-3 py-2 text-xs font-medium rounded-md bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap shrink-0"
          >
            Clear Editor
          </button>
        </div>
      </section>

      {/* Right Column: Saved Per-NPC Profiles */}
      <section className="xl:col-span-5 bg-[#111827] border border-slate-800 rounded-lg p-5 space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-slate-800 pb-4">
          <div>
            <h3 className="text-base font-semibold text-slate-50 tabular-nums">
              Saved NPC Profiles ({profiles.length})
            </h3>
            <p className="text-xs text-slate-400 mt-0.5">
              Active profiles overwrite matching NPCs live in the Model Viewer and BoneForge plugin.
            </p>
          </div>

          <div className="flex items-center gap-2 shrink-0">
            <input
              ref={profileFileInputRef}
              type="file"
              accept=".json,application/json"
              className="hidden"
              onChange={(e) => {
                const file = e.target.files?.[0];
                if (file) void handleImportProfilesFile(file);
                e.target.value = '';
              }}
            />
            <button
              type="button"
              onClick={() => profileFileInputRef.current?.click()}
              className="inline-flex items-center gap-1.5 px-2.5 py-1.5 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
            >
              <FileUp className="w-3.5 h-3.5" />
              <span>Import</span>
            </button>
            <button
              type="button"
              onClick={handleExportPluginConfigJson}
              disabled={profiles.length === 0}
              className="inline-flex items-center gap-1.5 px-2.5 py-1.5 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 disabled:opacity-40 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
            >
              <Download className="w-3.5 h-3.5" />
              <span>Export JSON</span>
            </button>
          </div>
        </div>

        <div className="relative">
          <Search className="w-3.5 h-3.5 text-slate-400 absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
          <input
            type="text"
            value={savedSearchQuery}
            onChange={(e) => setSavedSearchQuery(e.target.value)}
            placeholder="Search saved NPC profiles..."
            className="w-full bg-[#0B0F17] border border-slate-700 rounded-md pl-8 pr-3 py-2 text-xs text-slate-100 placeholder:text-slate-500 focus:outline-none focus:border-blue-500"
          />
        </div>

        {filteredProfiles.length === 0 ? (
          <div className="border border-dashed border-slate-800 rounded-md p-6 text-center space-y-2">
            <p className="text-xs text-slate-400">
              No saved Glamourer NPC profiles yet. Pick a target NPC and choose any design on the left to reflect it immediately in the Model Viewer.
            </p>
          </div>
        ) : (
          <div className="space-y-2.5 max-h-[580px] overflow-y-auto pr-1">
            {filteredProfiles.map((profile) => {
              const isSelected = editingId === profile.id;
              const profileMods = extractGlamourerModsFromJson(profile.designData);
              const raceLabel = HUMAN_BASE_TARGETS[0].race;
              void raceLabel;
              return (
                <div
                  key={profile.id}
                  className={`border rounded-md p-3.5 space-y-2.5 transition-colors ${
                    isSelected
                      ? 'bg-[#0F172A] border-blue-500/70'
                      : 'bg-[#0B0F17] border-slate-800 hover:border-slate-700'
                  }`}
                >
                  <div className="flex items-start justify-between gap-3">
                    <div className="min-w-0">
                      <button
                        type="button"
                        onClick={() => loadProfileIntoEditor(profile)}
                        className="text-sm font-semibold text-slate-100 hover:text-blue-400 transition-colors text-left truncate block w-full"
                      >
                        {profile.profileName}
                      </button>
                      <div className="text-xs text-slate-400 mt-0.5 truncate">
                        <span>{profile.actorNamePattern || 'By ModelChara ID'}</span>
                        {profile.modelId > 0 && (
                          <>
                            <span aria-hidden="true"> · </span>
                            <span className="font-mono tabular-nums">ID {profile.modelId}</span>
                          </>
                        )}
                        <span aria-hidden="true"> · </span>
                        <span>{profile.preserveBonesAndAnimations ? 'Bones Safe' : 'Full Params'}</span>
                        {profileMods.length > 0 && (
                          <>
                            <span aria-hidden="true"> · </span>
                            <span className="text-blue-300">{profileMods.join(', ')}</span>
                          </>
                        )}
                      </div>
                    </div>

                    <label className="inline-flex items-center gap-1.5 text-xs text-slate-300 cursor-pointer shrink-0 whitespace-nowrap">
                      <input
                        type="checkbox"
                        checked={profile.autoApply}
                        onChange={(e) => onToggleAutoApply(profile.id, e.target.checked)}
                        className="rounded border-slate-600 bg-slate-900 text-blue-500"
                      />
                      <span>Auto</span>
                    </label>
                  </div>

                  <div className="flex items-center justify-between gap-2 pt-1 border-t border-slate-800/70">
                    <div className="flex items-center gap-2">
                      <button
                        type="button"
                        onClick={() => loadProfileIntoEditor(profile)}
                        className="px-2.5 py-1 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
                      >
                        Edit
                      </button>
                      <button
                        type="button"
                        onClick={() => {
                          void navigator.clipboard?.writeText(profile.designData);
                          setCopiedId(profile.id);
                          setTimeout(() => setCopiedId(null), 1500);
                          onNotify(`Copied Glamourer design for ${profile.profileName}.`);
                        }}
                        className="inline-flex items-center gap-1 px-2.5 py-1 text-xs font-medium rounded bg-slate-800 hover:bg-slate-700 border border-slate-700 text-slate-200 transition-colors whitespace-nowrap"
                      >
                        {copiedId === profile.id ? (
                          <Check className="w-3 h-3 text-emerald-400" />
                        ) : (
                          <Copy className="w-3 h-3" />
                        )}
                        <span>Copy JSON</span>
                      </button>
                    </div>

                    <button
                      type="button"
                      onClick={() => {
                        onDeleteProfile(profile.id);
                        if (editingId === profile.id) setEditingId('');
                      }}
                      className="inline-flex items-center gap-1 px-2.5 py-1 text-xs font-medium rounded bg-slate-900 hover:bg-rose-950/60 border border-slate-800 hover:border-rose-700/60 text-slate-300 hover:text-rose-300 transition-colors whitespace-nowrap"
                    >
                      <Trash2 className="w-3 h-3" />
                      <span>Delete</span>
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </section>
    </div>
  );
}
