import { ChangeEvent } from '../../core/models';
import { largestChange } from './headline';

const GB = 1024 ** 3;

function event(path: string, deltaBytes: number): ChangeEvent {
  return { path, deltaBytes } as ChangeEvent;
}

describe('the Timeline headline', () => {
  it('names where a gain landed, not a larger deletion beside it', () => {
    const feed = [
      event('E:\\Datasets\\work', -79 * GB),
      event('E:\\Models', 70 * GB),
      event('E:\\ComfyUI', 56 * GB),
    ];

    expect(largestChange(feed, 47 * GB)).toEqual({
      path: 'E:\\Models',
      bytes: 70 * GB,
      withinNet: false,
    });
  });

  it('calls a change part of the net only when it fits in it', () => {
    const feed = [event('C:\\Games', 30 * GB), event('C:\\Temp', 17 * GB)];

    expect(largestChange(feed, 47 * GB)?.withinNet).toBeTrue();
  });

  it('names what left when the volume shrank', () => {
    const feed = [event('E:\\New', 90 * GB), event('E:\\Old', -100 * GB)];

    expect(largestChange(feed, -10 * GB)?.path).toBe('E:\\Old');
  });

  it('names nothing when nothing changed', () => {
    expect(largestChange([], 0)).toBeNull();
  });
});
