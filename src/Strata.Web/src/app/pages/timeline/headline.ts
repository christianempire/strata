import { ChangeEvent } from '../../core/models';

/** The change the headline names, and how it relates to the net figure beside it. */
export interface HeadlineChange {
  path: string;

  /** Size of the change, always positive. The verb carries the direction. */
  bytes: number;

  /**
   * Whether it can be called part of the net. A window that wrote 80 GB and deleted 33 gained 47,
   * and "80 GB of it" would be more than there was.
   */
  withinNet: boolean;
}

/**
 * The largest change in the direction the volume moved.
 *
 * It used to be the largest in either, which gave "gained 47.04 GB, and 79.43 GB of it left
 * E:\Datasets": a deletion offered as where the growth went.
 */
export function largestChange(feed: readonly ChangeEvent[], net: number): HeadlineChange | null {
  const direction = net >= 0 ? 1 : -1;
  let best: ChangeEvent | null = null;

  for (const event of feed) {
    if (event.deltaBytes * direction > (best ? best.deltaBytes * direction : 0)) {
      best = event;
    }
  }

  if (best === null) {
    return null;
  }

  const bytes = Math.abs(best.deltaBytes);

  return { path: best.path, bytes, withinNet: bytes <= Math.abs(net) };
}
