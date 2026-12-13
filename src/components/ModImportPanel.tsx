import {useMemo, useRef, useState} from 'react';
import {Check, Eye, FileUp, FolderInput, Plus, RefreshCw} from 'lucide-react';
import {HUMAN_BASE_TARGETS} from '../data/demihumans';
import {BODY_MOD_PACKS} from '../data/ffxivSkeletons';
import type {
  ActiveBodyModStatus,
  BodyModProportionId,
  BoneCategory,
  BoneInjectionRule,
  BossNpcModel,
  ImportedModBundle,
  ImportedSkinTexture,
} from '../types/boneforge';
import {createRuleId, parsePlainTextBoneList, parseUploadedModFile} from '../utils/modImporter';
import {InfoTooltip} from './InfoTooltip';

interface ModImportPanelProps {
  boss: BossNpcModel;
  activeRules: BoneInjectionRule[];
  humanBaseCode: string;
  onChangeHumanBaseCode: (code: string) => void;
  autoApplyPenumbraSwap: boolean;
  onToggleAutoApplyPenumbraSwap: (val: boolean) => void;
  autoApplyGlamourerMorph: boolean;
  onToggleAutoApplyGlamourerMorph: (val: boolean) => void;
  onTriggerLiveHumanSwap: (summary: string) => void;
  onRevertHumanSwap?: () => void;
  onImportRules: (
    incoming: BoneInjectionRule[],
    overwrite: boolean,
    message: string,
    bodyModMeta?: {
      bodyModName: string;
      presetId: BodyModProportionId;
      extractedSkinTex?: ImportedSkinTexture | null;
      importedAssets?: ImportedModBundle | null;
      isExplicitBodyMod?: boolean;
    },
  ) => void;
  onSelectBodyMod?: (modId: BodyModProportionId) => void;
  onOpenViewer?: () => void;
  bodyModStatus?: ActiveBodyModStatus | null;
}

const ALL_CATEGORIES: BoneCategory[] = [
  'Chest',
  'Pelvis & Glutes',
  'Torso',
  'Limbs',
  'Head & Face',
  'Appendages',
];

export function ModImportPanel({
  boss,
  activeRules,
  humanBaseCode,
  onChangeHumanBaseCode,
  autoApplyPenumbraSwap,
  onToggleAutoApplyPenumbraSwap,
  autoApplyGlamourerMorph,
  onToggleAutoApplyGlamourerMorph,
  onTriggerLiveHumanSwap,
  onRevertHumanSwap,
  onImportRules,
  onSelectBodyMod,
  onOpenViewer,
  bodyModStatus = null,
}: ModImportPanelProps) {
  const [selectedPackId, setSelectedPackId] = useState<string>(BODY_MOD_PACKS[0].id);
  const [enabledCategories, setEnabledCategories] = useState<Set<BoneCategory>>(new Set(ALL_CATEGORIES));
  const [selectedBoneNames, setSelectedBoneNames] = useState<Set<string>>(
    new Set(BODY_MOD_PACKS[0].bones.map((b) => b.boneName)),
  );
  const [overwriteExisting, setOverwriteExisting] = useState(true);
  const [pasteText, setPasteText] = useState('');
  const [importNotice, setImportNotice] = useState<string | null>(null);
  const [swapNotice, setSwapNotice] = useState<string | null>(null);
  const [isDragging, setIsDragging] = useState(false);
  const fileInputRef = useRef<HTMLInputElement | null>(null);

  const selectedPack = useMemo(
    () => BODY_MOD_PACKS.find((p) => p.id === selectedPackId) ?? BODY_MOD_PACKS[0],
    [selectedPackId],
  );

  const selectedHumanTarget = useMemo(
    () => HUMAN_BASE_TARGETS.find((h) => h.code === humanBaseCode) ?? HUMAN_BASE_TARGETS[0],
    [humanBaseCode],
  );

  const visiblePackBones = useMemo(
    () => selectedPack.bones.filter((b) => enabledCategories.has(b.category)),
    [selectedPack, enabledCategories],
  );

  const activeBoneSet = useMemo(() => new Set(activeRules.map((r) => r.boneName)), [activeRules]);

  const sourceSkeletonPath = useMemo(() => {
    const cleanCode = boss.modelCode.split(' ')[0];
    if (cleanCode.startsWith('d')) {
      return `chara/demihuman/${cleanCode}/skeleton/base/b0001/skl_${cleanCode}b0001.sklb`;
    }
    const mid = `m${String(boss.modelId).padStart(4, '0')}`;
    return `chara/monster/${mid}/skeleton/base/b0001/skl_${mid}b0001.sklb`;
  }, [boss]);

  const targetHumanSkeletonPath = `chara/human/${selectedHumanTarget.code}/skeleton/base/b0001/skl_${selectedHumanTarget.code}b0001.sklb`;

  const handleSelectPack = (packId: string) => {
    setSelectedPackId(packId);
    const pack = BODY_MOD_PACKS.find((p) => p.id === packId);
    if (pack) {
      setSelectedBoneNames(new Set(pack.bones.map((b) => b.boneName)));
    }
  };

  const toggleCategory = (cat: BoneCategory) => {
    setEnabledCategories((prev) => {
      const next = new Set(prev);
      if (next.has(cat)) next.delete(cat);
      else next.add(cat);
      return next;
    });
  };

  const toggleBoneSelection = (boneName: string) => {
    setSelectedBoneNames((prev) => {
      const next = new Set(prev);
      if (next.has(boneName)) next.delete(boneName);
      else next.add(boneName);
      return next;
    });
  };

  const handleImportSelectedPackBones = () => {
    const chosen = visiblePackBones
      .filter((b) => selectedBoneNames.has(b.boneName))
      .map((b) => ({
        ...b,
        id: createRuleId(),
      }));

    if (chosen.length === 0) {
      setImportNotice('Select at least one bone before applying.');
      return;
    }

    const msg = `${overwriteExisting ? 'Replaced' : 'Applied'} ${chosen.length} ${selectedPack.shortName} bones, skin & body sections live onto ${boss.name}.`;
    setImportNotice(msg);
    onImportRules(chosen, overwriteExisting, msg, {
      bodyModName: selectedPack.name,
      presetId: selectedPack.id as BodyModProportionId,
      isExplicitBodyMod: true,
    });
    onSelectBodyMod?.(selectedPack.id as BodyModProportionId);
  };

  const handleFiles = async (files: FileList | null) => {
    if (!files || files.length === 0) return;
    const fileArray = Array.from(files);
    const mergedRules = new Map<string, BoneInjectionRule>();
    const combinedAssets: ImportedModBundle = {mdls: [], textures: [], mtrls: []};
    let bestSkinTex: ImportedSkinTexture | null = null;
    let detectedPreset: BodyModProportionId | undefined;
    const summaries: string[] = [];

    for (const file of fileArray) {
      const result = await parseUploadedModFile(file);
      summaries.push(result.summary);
      if (!result.success) continue;
      if (result.detectedPresetId) detectedPreset = result.detectedPresetId;
      if (result.extractedSkinTex && !bestSkinTex) bestSkinTex = result.extractedSkinTex;
      for (const r of result.rules) {
        if (!mergedRules.has(r.boneName.toLowerCase())) {
          mergedRules.set(r.boneName.toLowerCase(), r);
        }
      }
      if (result.importedAssets) {
        combinedAssets.mdls.push(...result.importedAssets.mdls);
        combinedAssets.textures.push(...result.importedAssets.textures);
        combinedAssets.mtrls.push(...result.importedAssets.mtrls);
      }
    }

    const finalRules = Array.from(mergedRules.values());
    const combinedSummary = summaries[0] ?? 'Processed mod import.';
    setImportNotice(combinedSummary);

    const hasAssets =
      combinedAssets.mdls.length > 0 ||
      combinedAssets.textures.length > 0 ||
      combinedAssets.mtrls.length > 0;

    if (finalRules.length > 0 && !hasAssets && !bestSkinTex) {
      onImportRules(finalRules, overwriteExisting, combinedSummary);
      return;
    }

    if (finalRules.length > 0 || hasAssets) {
      const nameBlob = `${fileArray.map((f) => f.name).join(' ')} ${combinedSummary}`.toLowerCase();
      let resolvedPreset: BodyModProportionId = detectedPreset ?? 'bibo_plus';
      if (nameBlob.includes('yas')) resolvedPreset = 'yas_skeleton';
      else if (nameBlob.includes('ivcs')) resolvedPreset = 'ivcs2';
      else if (nameBlob.includes('tbse')) resolvedPreset = 'tbse';
      else if (nameBlob.includes('gen3')) resolvedPreset = 'gen3';

      onImportRules(finalRules, overwriteExisting, combinedSummary, {
        bodyModName: fileArray[0].name.replace(/\.[^.]+$/, ''),
        presetId: resolvedPreset,
        extractedSkinTex: bestSkinTex,
        importedAssets: hasAssets ? combinedAssets : null,
        isExplicitBodyMod: false,
      });
    }
  };

  const handlePasteImport = () => {
    if (!pasteText.trim()) return;
    const trimmed = pasteText.trim();
    if (trimmed.startsWith('{') || trimmed.startsWith('[')) {
      import('../utils/modImporter').then(({parseJsonBones}) => {
        const res = parseJsonBones(trimmed, 'Pasted Profile');
        setImportNotice(res.summary);
        if (res.success && res.rules.length > 0) {
          onImportRules(res.rules, overwriteExisting, res.summary);
        }
      });
      return;
    }

    const res = parsePlainTextBoneList(trimmed, 'Pasted Bone List');
    setImportNotice(res.summary);
    if (res.success && res.rules.length > 0) {
      onImportRules(res.rules, overwriteExisting, res.summary);
    }
  };

  const handleApplyLiveSwap = () => {
    const msg = `Queued live Penumbra & Glamourer Human Swap (${boss.name} -> ${selectedHumanTarget.label}).`;
    setSwapNotice(msg);
    onTriggerLiveHumanSwap(msg);
  };

  return (
    <div className="grid grid-cols-1 lg:grid-cols-12 gap-6">
      {/* Left: Body Mod Rig Importer */}
      <div className="lg:col-span-7 bg-[#111827] border border-slate-800 rounded-lg p-5 flex flex-col gap-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div>
            <div className="flex items-center gap-1.5">
              <h2 className="text-base font-semibold text-slate-100">Body Mod Kits &amp; Live Injection</h2>
              <InfoTooltip
                align="left"
                title="Live Body Mod & Smallclothes Injection"
                text="Replaces the character's bones, b0001 skin textures, and e0000 Smallclothes gear live across Chest/Torso, Arms, Legs, and Feet while converting Demi-Humans into playable Humans."
              />
            </div>
            <p className="text-xs text-slate-400 mt-0.5">
              Target: <span className="text-slate-200 font-medium">{boss.name}</span> ({boss.modelCode}) · Applies bones, skin &amp; Smallclothes (e0000) live.
            </p>
          </div>
          <label className="inline-flex items-center gap-1.5 text-xs text-slate-300 cursor-pointer select-none">
            <input
              type="checkbox"
              checked={overwriteExisting}
              onChange={(e) => setOverwriteExisting(e.target.checked)}
              className="rounded border-slate-600 bg-slate-900 text-blue-500 focus:ring-blue-500"
            />
            <span>Overwrite existing bones &amp; skin</span>
            <InfoTooltip
              align="right"
              title="Overwrite Bones & Skin"
              text="When checked, applying a body mod or injecting bones swaps the b0001 skin texture and equips Smallclothes (e0000) live while converting Demi-Humans to Human."
            />
          </label>
        </div>

        {/* Mod Pack Selector */}
        <div className="flex flex-wrap gap-1.5 p-1 bg-[#0B0F17] border border-slate-800/80 rounded-lg">
          {BODY_MOD_PACKS.map((pack) => {
            const active = pack.id === selectedPackId;
            return (
              <button
                key={pack.id}
                type="button"
                onClick={() => handleSelectPack(pack.id)}
                className={`px-3 py-1.5 text-xs font-medium rounded-md transition-colors whitespace-nowrap shrink-0 ${
                  active
                    ? 'bg-blue-600 text-white'
                    : 'text-slate-400 hover:text-slate-100 hover:bg-slate-800/70'
                }`}
              >
                {pack.shortName} ({pack.bones.length})
              </button>
            );
          })}
        </div>

        <div className="text-xs text-slate-300 leading-relaxed border-b border-slate-800/80 pb-3">
          <span className="font-semibold text-slate-100">{selectedPack.name}</span>
          <span className="mx-2 text-slate-600">·</span>
          <span>{selectedPack.description}</span>
        </div>

        {/* Region Filters */}
        <div className="flex flex-wrap items-center gap-1.5">
          <span className="text-xs text-slate-400 mr-1">Regions:</span>
          {ALL_CATEGORIES.map((cat) => {
            const active = enabledCategories.has(cat);
            return (
              <button
                key={cat}
                type="button"
                onClick={() => toggleCategory(cat)}
                className={`px-2.5 py-1 text-xs rounded border transition-colors whitespace-nowrap shrink-0 ${
                  active
                    ? 'bg-slate-800 border-blue-500/60 text-blue-200'
                    : 'bg-transparent border-slate-800 text-slate-500 hover:text-slate-300'
                }`}
              >
                {cat}
              </button>
            );
          })}
        </div>

        {/* Bone Checklist */}
        <div className="border border-slate-800 rounded-md overflow-hidden">
          <div className="flex items-center justify-between px-3 py-2 bg-[#0D131F] border-b border-slate-800 text-xs text-slate-400">
            <div className="flex items-center gap-3">
              <button
                type="button"
                onClick={() => setSelectedBoneNames(new Set(visiblePackBones.map((b) => b.boneName)))}
                className="text-blue-400 hover:text-blue-300 font-medium"
              >
                Select All ({visiblePackBones.length})
              </button>
              <button
                type="button"
                onClick={() => setSelectedBoneNames(new Set())}
                className="text-slate-400 hover:text-slate-200"
              >
                Clear
              </button>
            </div>
            <span className="tabular-nums">
              {visiblePackBones.filter((b) => selectedBoneNames.has(b.boneName)).length} selected
            </span>
          </div>

          <div className="max-h-[300px] overflow-y-auto divide-y divide-slate-800/60">
            {visiblePackBones.map((bone) => {
              const checked = selectedBoneNames.has(bone.boneName);
              const alreadyOnTarget = activeBoneSet.has(bone.boneName);
              return (
                <label
                  key={bone.boneName}
                  className="flex items-center justify-between px-3 py-2 hover:bg-slate-800/35 cursor-pointer text-xs"
                >
                  <div className="flex items-center gap-3 min-w-0">
                    <input
                      type="checkbox"
                      checked={checked}
                      onChange={() => toggleBoneSelection(bone.boneName)}
                      className="rounded border-slate-600 bg-slate-900 text-blue-500 focus:ring-blue-500"
                    />
                    <span className="font-mono text-slate-100 font-medium">{bone.boneName}</span>
                    <span className="text-slate-500 truncate">{bone.category}</span>
                  </div>
                  <div className="flex items-center gap-4 shrink-0">
                    <span className="font-mono text-slate-400">
                      anchor: <span className="text-slate-200">{bone.parentBoneName}</span>
                    </span>
                    <span className={`w-16 text-right ${alreadyOnTarget ? 'text-emerald-400' : 'text-slate-500'}`}>
                      {alreadyOnTarget ? 'Active' : 'Missing'}
                    </span>
                  </div>
                </label>
              );
            })}
            {visiblePackBones.length === 0 && (
              <div className="p-6 text-center text-xs text-slate-500">
                No bones match the selected regions in {selectedPack.shortName}.
              </div>
            )}
          </div>
        </div>

        <div className="flex flex-wrap items-center justify-between gap-3 pt-1">
          <div className="flex flex-wrap items-center gap-2">
            <button
              type="button"
              onClick={handleImportSelectedPackBones}
              className="inline-flex items-center gap-2 px-4 py-2 text-xs font-medium bg-blue-600 hover:bg-blue-500 text-white rounded-md transition-colors whitespace-nowrap shrink-0"
            >
              <Plus className="w-3.5 h-3.5" />
              <span>Apply {selectedPack.shortName} Live</span>
            </button>

            {onOpenViewer && (
              <button
                type="button"
                onClick={() => {
                  onSelectBodyMod?.(selectedPack.id as BodyModProportionId);
                  onOpenViewer();
                }}
                className="inline-flex items-center gap-1.5 px-3 py-2 text-xs font-medium bg-slate-800 hover:bg-slate-700 text-slate-100 border border-slate-700 rounded-md transition-colors whitespace-nowrap shrink-0"
              >
                <Eye className="w-3.5 h-3.5" />
                <span>View on Model</span>
              </button>
            )}
          </div>

          {importNotice && (
            <span className="inline-flex items-center gap-1.5 text-xs text-emerald-400 truncate">
              <Check className="w-3.5 h-3.5 shrink-0" />
              <span className="truncate">{importNotice}</span>
            </span>
          )}
        </div>
      </div>

      {/* Right Column: Live Human Swap (Penumbra / Glamourer IPC) + Direct File Importer */}
      <div className="lg:col-span-5 flex flex-col gap-6">
        {/* Merged Live Human Swap Box */}
        <div className="bg-[#111827] border border-slate-800 rounded-lg p-5 flex flex-col gap-4">
          <div>
            <div className="flex items-center gap-1.5">
              <h2 className="text-base font-semibold text-slate-100">Live Human Swap (Penumbra &amp; Glamourer)</h2>
              <InfoTooltip
                align="right"
                title="Live Human Swap"
                text="Redirects the active NPC or demi-human to a playable human skeleton and race morphology live via Penumbra and Glamourer IPC—no mod exports needed."
              />
            </div>
            <p className="text-xs text-slate-400 mt-0.5">
              Map <span className="text-slate-200 font-medium">{boss.name}</span> onto a playable human base live in-game.
            </p>
          </div>

          <div>
            <label className="block text-[11px] text-slate-400 mb-1">
              Target Playable Base
            </label>
            <select
              value={humanBaseCode}
              onChange={(e) => onChangeHumanBaseCode(e.target.value)}
              className="w-full bg-[#0B0F17] border border-slate-700 rounded px-2.5 py-1.5 text-xs text-slate-100 focus:outline-none focus:border-blue-500"
            >
              {HUMAN_BASE_TARGETS.map((h) => (
                <option key={h.code} value={h.code}>
                  {h.label}
                </option>
              ))}
            </select>
          </div>

          <div className="p-3 rounded-md bg-[#0B0F17] border border-slate-800 space-y-1.5 text-[11px] font-mono">
            <div className="text-slate-400">
              Source: <span className="text-slate-200 break-all">{sourceSkeletonPath}</span>
            </div>
            <div className="text-slate-400">
              Target: <span className="text-blue-300 break-all">{targetHumanSkeletonPath}</span>
            </div>
          </div>

          <div className="space-y-2 text-xs text-slate-300">
            <label className="flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={autoApplyPenumbraSwap}
                onChange={(e) => onToggleAutoApplyPenumbraSwap(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Auto-apply Penumbra skeleton swap on NPC load</span>
            </label>
            <label className="flex items-center gap-2 cursor-pointer">
              <input
                type="checkbox"
                checked={autoApplyGlamourerMorph}
                onChange={(e) => onToggleAutoApplyGlamourerMorph(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 text-blue-500"
              />
              <span>Reflect race morph live via Glamourer IPC</span>
            </label>
          </div>

          <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
            <div className="flex flex-wrap items-center gap-2">
              <button
                type="button"
                onClick={handleApplyLiveSwap}
                className="inline-flex items-center gap-1.5 px-3.5 py-2 text-xs font-medium bg-blue-600 hover:bg-blue-500 text-white rounded-md transition-colors whitespace-nowrap shrink-0"
              >
                <RefreshCw className="w-3.5 h-3.5" />
                <span>Convert Demi-Human -&gt; Human (Penumbra + Glamourer)</span>
              </button>

              {onRevertHumanSwap && (
                <button
                  type="button"
                  onClick={() => {
                    onRevertHumanSwap();
                    setSwapNotice(`Reverted ${boss.name} to native monster/demi-human form.`);
                  }}
                  className="px-3 py-2 text-xs font-medium bg-slate-800 hover:bg-slate-700 text-slate-200 border border-slate-700 rounded-md transition-colors whitespace-nowrap shrink-0"
                >
                  Revert to Native
                </button>
              )}
            </div>

            {swapNotice && (
              <span className="text-[11px] text-emerald-400">{swapNotice}</span>
            )}
          </div>

          {bodyModStatus && (
            <div
              className={`rounded-md border px-3 py-2 text-[11px] ${
                bodyModStatus.penumbraRecognizedAsHuman
                  ? 'border-emerald-700/60 bg-emerald-950/30 text-emerald-300'
                  : 'border-sky-800/60 bg-[#0B1220] text-sky-300'
              }`}
            >
              <div className="font-medium">
                Model Viewer Status: {bodyModStatus.bodyModName} ({bodyModStatus.importedBoneCount} bones)
              </div>
              {bodyModStatus.isDemiHuman && (
                <div className="mt-0.5 text-slate-300">
                  {bodyModStatus.penumbraRecognizedAsHuman
                    ? `Penumbra recognizes ${bodyModStatus.subjectName} as Human (${bodyModStatus.humanBaseCode}) in '${bodyModStatus.collectionName}'.`
                    : 'Click Convert Demi-Human -> Human above to register human mode with Penumbra.'}
                </div>
              )}
            </div>
          )}
        </div>

        {/* Direct File & Bone List Importer (no JSON dump) */}
        <div className="bg-[#111827] border border-slate-800 rounded-lg p-5 flex flex-col gap-3">
          <div>
            <div className="flex items-center gap-1.5">
              <h3 className="text-sm font-semibold text-slate-100">Import Body Mod / Model File</h3>
              <InfoTooltip
                align="right"
                title="Mod File Importer"
                text="Extracts bones, .mdl meshes (including Top/body parts), .mtrl links, and .tex textures from .pmp, .ttmp2, .mdl, .tex, or .sklb files and proportions them live in the viewer."
              />
            </div>
            <p className="text-xs text-slate-400 mt-0.5">
              Drop a <code className="text-slate-300">.pmp</code>, <code className="text-slate-300">.ttmp2</code>, <code className="text-slate-300">.mdl</code>, <code className="text-slate-300">.tex</code>, or <code className="text-slate-300">.sklb</code> file.
            </p>
          </div>

          <div
            onDragOver={(e) => {
              e.preventDefault();
              setIsDragging(true);
            }}
            onDragLeave={() => setIsDragging(false)}
            onDrop={(e) => {
              e.preventDefault();
              setIsDragging(false);
              void handleFiles(e.dataTransfer.files);
            }}
            className={`border border-dashed rounded-lg p-4 text-center transition-colors ${
              isDragging
                ? 'border-blue-500 bg-blue-500/10'
                : 'border-slate-700 bg-[#0B0F17] hover:border-slate-600'
            }`}
          >
            <FileUp className="w-5 h-5 text-slate-400 mx-auto mb-1.5" />
            <p className="text-xs text-slate-200 font-medium">Drop a Bibo+, YAS, IVCS, or custom Top/.mdl file</p>
            <input
              ref={fileInputRef}
              type="file"
              multiple
              accept=".mdl,.mtrl,.tex,.sklb,.pmp,.ttmp2,.zip,.json,.txt"
              onChange={(e) => void handleFiles(e.target.files)}
              className="hidden"
            />
            <button
              type="button"
              onClick={() => fileInputRef.current?.click()}
              className="mt-2.5 inline-flex items-center gap-1.5 px-3 py-1 text-xs font-medium bg-slate-800 hover:bg-slate-700 text-slate-100 rounded border border-slate-700 transition-colors"
            >
              <FolderInput className="w-3.5 h-3.5" />
              <span>Choose File</span>
            </button>
          </div>

          <textarea
            value={pasteText}
            onChange={(e) => setPasteText(e.target.value)}
            placeholder={`j_mune_l\nj_mune_r\niv_chichi_l\niv_c_rib_l`}
            rows={4}
            className="w-full rounded-md bg-[#0B0F17] border border-slate-800 px-3 py-2 text-xs font-mono text-slate-200 placeholder:text-slate-600 focus:outline-none focus:border-blue-500"
          />
          <button
            type="button"
            onClick={handlePasteImport}
            disabled={!pasteText.trim()}
            className="self-start px-3.5 py-1.5 text-xs font-medium bg-slate-800 hover:bg-slate-700 disabled:opacity-40 text-slate-100 rounded border border-slate-700 transition-colors"
          >
            Import Pasted Bones
          </button>
        </div>
      </div>
    </div>
  );
}
