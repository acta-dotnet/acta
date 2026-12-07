export interface IndexedVirtualRow {
  index: number;
  start: number;
  end: number;
}

export interface RenderedVirtualRow<T, TVirtualRow extends IndexedVirtualRow> {
  item: T;
  key: string | number;
  virtualRow: TVirtualRow;
}

const DEFAULT_VIEWPORT_HEIGHT = 600;

/** Computes the fixed-row-height virtual slice plus overscan around the current scroll offset. */
export function computeVirtualWindow(
  count: number,
  rowHeight: number,
  scrollTop: number,
  viewportHeight: number,
  overscan: number
): IndexedVirtualRow[] {
  if (count <= 0 || rowHeight <= 0) return [];
  const effectiveViewport = viewportHeight > 0 ? viewportHeight : DEFAULT_VIEWPORT_HEIGHT;
  const maxScroll = Math.max(0, count * rowHeight - effectiveViewport);
  const clampedScroll = Math.max(0, Math.min(scrollTop, maxScroll));
  const firstVisible = Math.floor(clampedScroll / rowHeight);
  const lastVisible = Math.min(count - 1, Math.ceil((clampedScroll + effectiveViewport) / rowHeight) - 1);
  const startIndex = Math.max(0, firstVisible - overscan);
  const endIndex = Math.min(count - 1, Math.max(startIndex, lastVisible + overscan));
  const rows: IndexedVirtualRow[] = [];
  for (let index = startIndex; index <= endIndex; index++) {
    rows.push({ index, start: index * rowHeight, end: (index + 1) * rowHeight });
  }
  return rows;
}

export function renderedVirtualRows<T, TVirtualRow extends IndexedVirtualRow>(
  virtualRows: readonly TVirtualRow[],
  items: readonly T[],
  rowKey: (row: T) => string | number
): RenderedVirtualRow<T, TVirtualRow>[] {
  const rendered: RenderedVirtualRow<T, TVirtualRow>[] = [];
  for (const virtualRow of virtualRows) {
    const item = items[virtualRow.index];
    if (item === undefined) continue;
    rendered.push({ item, key: rowKey(item), virtualRow });
  }
  return rendered;
}
