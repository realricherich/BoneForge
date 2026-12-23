import {useState} from 'react';
import {Check, Copy, Download, FileCode2, FolderOpen} from 'lucide-react';
import {PLUGIN_SOURCE_FILES} from '../data/pluginFiles';
import {InfoTooltip} from './InfoTooltip';

interface DevPluginFilesPanelProps {
  onDownloadBundle: () => void;
}

export function DevPluginFilesPanel({onDownloadBundle}: DevPluginFilesPanelProps) {
  const [selectedPath, setSelectedPath] = useState<string>(PLUGIN_SOURCE_FILES[4].path);
  const [copiedPath, setCopiedPath] = useState<string | null>(null);

  const activeFile = PLUGIN_SOURCE_FILES.find((f) => f.path === selectedPath) ?? PLUGIN_SOURCE_FILES[0];
  const pluginVersion = (() => {
    try {
      const manifest = PLUGIN_SOURCE_FILES.find((f) => f.path === 'BoneForge/BoneForge.json');
      if (!manifest) return '1.1.8.0';
      const parsed = JSON.parse(manifest.content) as {AssemblyVersion?: string};
      return parsed.AssemblyVersion ?? '1.1.8.0';
    } catch {
      return '1.1.8.0';
    }
  })();

  const handleCopy = async () => {
    await navigator.clipboard.writeText(activeFile.content);
    setCopiedPath(activeFile.path);
    setTimeout(() => setCopiedPath(null), 1800);
  };

  return (
    <div className="space-y-6">
      <div className="bg-[#111827] border border-slate-800 rounded-lg p-5 flex flex-col lg:flex-row lg:items-center justify-between gap-4">
        <div className="flex items-start sm:items-center gap-3.5">
          <img
            src="/devPlugin/BoneForge/images/icon.png"
            alt="BoneForge plugin icon"
            referrerPolicy="no-referrer"
            className="w-11 h-11 rounded-lg border border-slate-700/80 object-cover shrink-0 bg-slate-900"
          />
          <div className="space-y-1">
            <div className="flex items-center gap-1.5">
              <h2 className="text-base font-semibold text-slate-100">
                Dalamud Dev Plugin (v{pluginVersion} · API 15 · Author: richerich)
              </h2>
              <InfoTooltip
                align="left"
                title="Drop-In Installation"
                text="The zip includes the compiled BoneForge folder (modular DLLs, deps, icon, and JSON manifest) ready to drop into XIVLauncher devPlugins, plus full C# source files."
              />
            </div>
            <p className="text-xs text-slate-400 leading-relaxed">
              Extract the <code className="text-slate-200">BoneForge/</code> folder into{' '}
              <code className="text-blue-300">%appdata%\XIVLauncher\devPlugins\BoneForge\</code>, enable Dev Plugins in{' '}
              <code className="text-slate-200">/xlsettings</code>, and type <code className="text-slate-200">/boneforge</code> in-game.
            </p>
          </div>
        </div>

        <button
          type="button"
          onClick={onDownloadBundle}
          className="inline-flex items-center gap-2 px-4 py-2 text-xs font-medium bg-blue-600 hover:bg-blue-500 text-white rounded-md transition-colors whitespace-nowrap shrink-0 self-start lg:self-auto"
        >
          <Download className="w-3.5 h-3.5" />
          <span>Download Drop-In Plugin (.zip)</span>
        </button>
      </div>

      <div className="grid grid-cols-1 lg:grid-cols-12 gap-6">
        <div className="lg:col-span-4 bg-[#111827] border border-slate-800 rounded-lg overflow-hidden">
          <div className="px-4 py-3 border-b border-slate-800 flex items-center gap-2 text-xs font-semibold text-slate-200">
            <FolderOpen className="w-4 h-4 text-blue-400" />
            <span>Plugin Source Files ({PLUGIN_SOURCE_FILES.length})</span>
          </div>

          <div className="divide-y divide-slate-800/60 max-h-[540px] overflow-y-auto">
            {PLUGIN_SOURCE_FILES.map((file) => {
              const selected = file.path === activeFile.path;
              return (
                <button
                  key={file.path}
                  type="button"
                  onClick={() => setSelectedPath(file.path)}
                  className={`w-full text-left px-4 py-2.5 transition-colors flex items-start gap-2.5 ${
                    selected ? 'bg-blue-600/15 text-slate-100' : 'text-slate-400 hover:bg-slate-800/40 hover:text-slate-200'
                  }`}
                >
                  <FileCode2 className={`w-4 h-4 mt-0.5 shrink-0 ${selected ? 'text-blue-400' : 'text-slate-500'}`} />
                  <div className="min-w-0">
                    <div className="text-xs font-mono font-medium truncate">{file.path}</div>
                    <div className="text-[11px] text-slate-500 truncate mt-0.5">{file.description}</div>
                  </div>
                </button>
              );
            })}
          </div>
        </div>

        <div className="lg:col-span-8 bg-[#111827] border border-slate-800 rounded-lg overflow-hidden flex flex-col">
          <div className="px-4 py-3 border-b border-slate-800 flex items-center justify-between gap-3">
            <div className="min-w-0">
              <div className="text-xs font-mono font-semibold text-slate-100 truncate">{activeFile.path}</div>
              <div className="text-[11px] text-slate-400 truncate">{activeFile.description}</div>
            </div>
            <button
              type="button"
              onClick={() => void handleCopy()}
              className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium bg-slate-800 hover:bg-slate-700 text-slate-100 border border-slate-700 rounded transition-colors whitespace-nowrap shrink-0"
            >
              {copiedPath === activeFile.path ? (
                <Check className="w-3.5 h-3.5 text-emerald-400" />
              ) : (
                <Copy className="w-3.5 h-3.5" />
              )}
              <span>{copiedPath === activeFile.path ? 'Copied' : 'Copy File'}</span>
            </button>
          </div>

          <pre className="flex-1 max-h-[540px] overflow-auto bg-[#0B0F17] p-4 text-xs font-mono text-slate-200 leading-relaxed">
            {activeFile.content}
          </pre>
        </div>
      </div>
    </div>
  );
}
