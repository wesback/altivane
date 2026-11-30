/** A projected annotation and its box size in CSS pixels. */
export type HangarLabelBox = {
  id: string;
  x: number;
  y: number;
  width: number;
  height: number;
  anchor: 'above' | 'below' | 'center';
};

type LabelPosition = { id: string; left: number; top: number };
type PlacedLabel = LabelPosition & { width: number; height: number };

/** A control overlay to avoid, in stage-relative CSS pixels. */
export type HangarLabelObstacle = { left: number; top: number; width: number; height: number };

/**
 * Places higher-priority annotations first, as close as possible to their anchors.
 * Returns null for a label that cannot fit without obscuring an earlier label.
 */
export function layoutHangarLabels(
  labels: readonly HangarLabelBox[],
  stage: { width: number; height: number },
  obstacles: readonly HangarLabelObstacle[] = [],
): Array<LabelPosition | null> {
  if (!Number.isFinite(stage.width) || !Number.isFinite(stage.height) || stage.width <= 0 || stage.height <= 0) {
    throw new RangeError('Label stage dimensions must be finite and positive');
  }
  const margin = 4;
  const gap = 4;
  const placed: PlacedLabel[] = obstacles.map((obstacle, index) => {
    if (![obstacle.left, obstacle.top, obstacle.width, obstacle.height].every(Number.isFinite)
        || obstacle.width < 0 || obstacle.height < 0) {
      throw new RangeError('Obstacle coordinates must be finite and sizes nonnegative');
    }
    return { id: `obstacle-${index}`, ...obstacle };
  });
  return labels.map(label => {
    if (![label.x, label.y, label.width, label.height].every(Number.isFinite) || label.width < 0 || label.height < 0) {
      throw new RangeError('Label coordinates must be finite and sizes nonnegative');
    }
    const maxLeft = stage.width - margin - label.width;
    const maxTop = stage.height - margin - label.height;
    if (maxLeft < margin || maxTop < margin) return null;
    const clamp = (value: number, max: number) => Math.max(margin, Math.min(max, value));
    const left = clamp(label.x - label.width / 2, maxLeft);
    const top = clamp(label.y - (label.anchor === 'above' ? label.height : label.anchor === 'center' ? label.height / 2 : 0), maxTop);
    const xs = new Set([left, margin, maxLeft]);
    const ys = new Set([top, margin, maxTop]);
    for (const other of placed) {
      xs.add(clamp(other.left - label.width - gap, maxLeft));
      xs.add(clamp(other.left + other.width + gap, maxLeft));
      ys.add(clamp(other.top - label.height - gap, maxTop));
      ys.add(clamp(other.top + other.height + gap, maxTop));
    }
    let best: LabelPosition | null = null;
    let bestDistance = Infinity;
    for (const candidateLeft of xs) {
      for (const candidateTop of ys) {
        const overlaps = placed.some(other =>
          candidateLeft < other.left + other.width + gap
          && candidateLeft + label.width + gap > other.left
          && candidateTop < other.top + other.height + gap
          && candidateTop + label.height + gap > other.top);
        if (overlaps) continue;
        const distance = (candidateLeft - left) ** 2 + (candidateTop - top) ** 2;
        if (distance < bestDistance) {
          best = { id: label.id, left: candidateLeft, top: candidateTop };
          bestDistance = distance;
        }
      }
    }
    if (best) placed.push({ ...best, width: label.width, height: label.height });
    return best;
  });
}
