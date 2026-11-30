import { describe, expect, it } from 'vitest';
import { layoutHangarLabels, type HangarLabelBox } from '../src/hangar/labelLayout';

const profiles = [
  { width: 836, height: 563 },
  { width: 996, height: 859 },
  { width: 358, height: 474 },
];

describe.each(profiles)('scene label layout at $width × $height', stage => {
  it('keeps projected annotations inside the stage without covering one another', () => {
    const x = stage.width * 0.5;
    const y = stage.height * 0.65;
    const labels: HangarLabelBox[] = [
      { id: 'data-room', x, y, width: 90, height: 32, anchor: 'above' },
      { id: 'nearest', x: stage.width * 0.5, y: stage.height * 0.4, width: 66, height: 32, anchor: 'above' },
      { id: 'locator', x: x - 5, y, width: 96, height: 32, anchor: 'above' },
      { id: 'rack-units', x, y: y + 3, width: 84, height: 90, anchor: 'below' },
      { id: 'aircraft-a', x: stage.width * 0.28, y: stage.height * 0.38, width: 112, height: 80, anchor: 'above' },
      { id: 'aircraft-b', x: stage.width * 0.5, y: stage.height * 0.38, width: 112, height: 80, anchor: 'above' },
      { id: 'aircraft-c', x: stage.width * 0.72, y: stage.height * 0.38, width: 112, height: 80, anchor: 'above' },
    ];
    const positions = layoutHangarLabels(labels, stage);
    expect(positions.map(position => position?.id)).toEqual(labels.map(label => label.id));

    for (let i = 0; i < labels.length; i += 1) {
      const current = positions[i]!;
      expect(current.left).toBeGreaterThanOrEqual(0);
      expect(current.top).toBeGreaterThanOrEqual(0);
      expect(current.left + labels[i].width).toBeLessThanOrEqual(stage.width);
      expect(current.top + labels[i].height).toBeLessThanOrEqual(stage.height);
      for (let j = 0; j < i; j += 1) {
        const earlier = positions[j]!;
        const separate = current.left >= earlier.left + labels[j].width
          || earlier.left >= current.left + labels[i].width
          || current.top >= earlier.top + labels[j].height
          || earlier.top >= current.top + labels[i].height;
        expect(separate, `${labels[i].id} overlaps ${labels[j].id}`).toBe(true);
      }
    }
  });
});

it('preserves earlier labels and reports when another annotation cannot fit', () => {
  const labels: HangarLabelBox[] = [
    { id: 'first', x: 80, y: 80, width: 100, height: 80, anchor: 'above' },
    { id: 'second', x: 80, y: 80, width: 100, height: 80, anchor: 'above' },
  ];
  expect(layoutHangarLabels(labels, { width: 160, height: 90 })).toEqual([
    { id: 'first', left: 30, top: 4 },
    null,
  ]);
  expect(labels[0]).toEqual({ id: 'first', x: 80, y: 80, width: 100, height: 80, anchor: 'above' });
  expect(() => layoutHangarLabels(labels, { width: 0, height: 90 })).toThrow(RangeError);
});

it('keeps annotations clear of controls that overlay the scene', () => {
  const label: HangarLabelBox = { id: 'case', x: 45, y: 30, width: 60, height: 24, anchor: 'above' };
  const obstacle = { left: 0, top: 0, width: 90, height: 50 };
  const position = layoutHangarLabels([label], { width: 200, height: 120 }, [obstacle])[0];
  expect(position).toEqual({ id: 'case', left: 15, top: 54 });
});
