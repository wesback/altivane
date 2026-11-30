import type { Actor, AircraftCategory } from './model';

export function AltivaneMark({ size = 36 }: { size?: number }) {
  return (
    <svg className="av-mark" width={size} height={size} viewBox="0 0 48 48" aria-hidden="true" focusable="false">
      <circle className="av-mark-ring" cx="24" cy="24" r="20" fill="none" strokeWidth="2" />
      <path className="av-mark-wing" d="M10 33L23 10h4l11 23h-5l-8-17-9 17z" />
      <path className="av-mark-swoosh" d="M19 27h12l2 4H17z" />
    </svg>
  );
}

export function AltivaneLogo({ inverse = false }: { inverse?: boolean }) {
  return (
    <span className={`av-logo${inverse ? ' av-logo-inverse' : ''}`}>
      <AltivaneMark />
      <span className="av-logo-text">
        <span className="av-logo-word">ALTIVANE</span>
        <span className="av-logo-sub">Aviation Capital</span>
      </span>
    </span>
  );
}

const DIMENSIONS: Record<AircraftCategory, { length: number; height: number }> = {
  regional: { length: 250, height: 22 },
  'narrow-body': { length: 300, height: 26 },
  'wide-body': { length: 350, height: 34 },
};

export function AircraftArt({ category, className = '', title }: { category: AircraftCategory; className?: string; title?: string }) {
  const { length, height } = DIMENSIONS[category];
  const left = (390 - length) / 2;
  const right = left + length;
  const top = 72 - height / 2;
  const bottom = 72 + height / 2;
  const at = (fraction: number) => left + length * fraction;
  const windows = Array.from({ length: 13 }, (_, index) => at(0.18 + index * 0.047));
  const wing = `${at(0.38)},${bottom - 4} ${at(0.65)},${top + height * 0.6} ${at(0.55)},${bottom + 7} ${at(0.41)},${bottom + 12}`;
  return (
    <svg className={`av-aircraft ${className}`} viewBox="0 0 390 128" role={title ? 'img' : undefined} aria-label={title} aria-hidden={title ? undefined : true} focusable="false">
      <ellipse className="av-aircraft-shadow" cx="195" cy="118" rx={length * 0.43} ry="3" />
      <polygon className="av-aircraft-fin" points={`${at(0.77)},${top + 2} ${at(0.87)},${top - 30} ${at(0.94)},${top - 30} ${at(0.96)},${top + 5}`} />
      <path className="av-aircraft-body" d={`M ${left} 74 Q ${left + 5} ${top} ${at(0.12)} ${top} H ${at(0.83)} Q ${at(0.94)} ${top} ${right} 70 L ${right} 74 Q ${at(0.91)} ${bottom} ${at(0.78)} ${bottom} H ${at(0.13)} Q ${left} ${bottom} ${left} 74 Z`} />
      <line className="av-aircraft-cheat" x1={at(0.1)} y1={bottom - 5} x2={at(0.82)} y2={bottom - 5} />
      <polygon className="av-aircraft-stab" points={`${at(0.82)},${top + 8} ${at(0.99)},${top + 4} ${at(0.93)},${top + 12}`} />
      {windows.map((x) => <rect key={x} className="av-aircraft-window" x={x} y={top + 6} width="3" height="4" rx="1" />)}
      <polygon className="av-aircraft-cockpit" points={`${at(0.035)},${top + 9} ${at(0.08)},${top + 4} ${at(0.11)},${top + 4} ${at(0.1)},${top + 10}`} />
      <rect className="av-aircraft-door" x={at(0.14)} y={top + 4} width="6" height={height - 8} rx="1" />
      <polygon className="av-aircraft-wing" points={wing} />
      <rect className="av-aircraft-engine" x={at(0.36)} y={bottom + 1} width={length * 0.13} height={height * 0.45} rx={height * 0.22} />
      <ellipse className="av-aircraft-engine-lip" cx={at(0.37)} cy={bottom + 1 + height * 0.225} rx="3" ry={height * 0.18} />
      <g className="av-aircraft-tail-mark" transform={`translate(${at(0.88)} ${top - 23})`}>
        <path d="M0 16L5 2h3l6 14h-3L6.5 6 3 16z" />
      </g>
    </svg>
  );
}

export function ActorGlyph({ actor, size = 16 }: { actor: Actor; size?: number }) {
  if (actor === 'ai') {
    return (
      <svg className="av-glyph av-glyph-ai" width={size} height={size} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
        <path d="M4 5L8 3l4 2v5l-4 3-4-3z" fill="none" stroke="currentColor" strokeWidth="1.4" />
        <circle cx="8" cy="8" r="2" />
      </svg>
    );
  }
  if (actor === 'human') {
    return (
      <svg className="av-glyph av-glyph-human" width={size} height={size} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
        <circle cx="8" cy="4.5" r="2.5" />
        <path d="M3 13v-1c0-2 2-3.5 5-3.5s5 1.5 5 3.5v1z" />
      </svg>
    );
  }
  return (
    <svg className="av-glyph av-glyph-rules" width={size} height={size} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <rect x="2.5" y="2.5" width="11" height="11" rx="2" />
      <path className="av-glyph-hole" d="M5 5h6v1.5H5zm0 3h6v1.5H5zm0 3h4v1.5H5z" />
    </svg>
  );
}

export function ActorTag({ actor, label }: { actor: Actor; label: string }) {
  return (
    <span className={`av-actor av-actor-${actor}`}>
      <ActorGlyph actor={actor} size={14} />
      {label}
    </span>
  );
}

export function CheckIcon() {
  return (
    <svg className="av-check" width="14" height="14" viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <path d="M2.5 8l3.5 4 7.5-8" fill="none" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

export function DocumentIcon() {
  return (
    <svg className="av-doc-icon" width="18" height="18" viewBox="0 0 20 20" aria-hidden="true" focusable="false">
      <rect x="4" y="2" width="12" height="16" rx="1.5" fill="none" strokeWidth="1.5" />
      <path d="M7 6h6M7 10h6M7 14h4" fill="none" strokeWidth="1.5" strokeLinecap="round" />
    </svg>
  );
}
