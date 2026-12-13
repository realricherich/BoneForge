import {useState} from 'react';
import {HelpCircle} from 'lucide-react';

interface InfoTooltipProps {
  title?: string;
  text: string;
  align?: 'left' | 'right' | 'center';
}

export function InfoTooltip({title, text, align = 'center'}: InfoTooltipProps) {
  const [open, setOpen] = useState(false);

  const posClass =
    align === 'left'
      ? 'left-0'
      : align === 'right'
        ? 'right-0'
        : 'left-1/2 -translate-x-1/2';

  return (
    <span
      className="relative inline-flex items-center align-middle"
      onMouseEnter={() => setOpen(true)}
      onMouseLeave={() => setOpen(false)}
    >
      <button
        type="button"
        onFocus={() => setOpen(true)}
        onBlur={() => setOpen(false)}
        onClick={(e) => {
          e.stopPropagation();
          setOpen((v) => !v);
        }}
        aria-label={title ? `Help: ${title}` : 'More info'}
        className="text-slate-500 hover:text-blue-400 focus:text-blue-400 focus:outline-none transition-colors p-0.5"
      >
        <HelpCircle className="w-3.5 h-3.5" />
      </button>

      {open && (
        <span
          role="tooltip"
          className={`pointer-events-none absolute top-full mt-1.5 w-64 rounded-md bg-[#0C121D] border border-slate-700 px-3 py-2 text-[11px] leading-relaxed text-slate-200 shadow-xl z-50 ${posClass}`}
        >
          {title && (
            <span className="block font-semibold text-slate-100 mb-0.5">{title}</span>
          )}
          <span className="block text-slate-300 font-normal">{text}</span>
        </span>
      )}
    </span>
  );
}
