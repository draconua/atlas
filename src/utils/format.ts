import type { TreemapNode } from "../types";

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 Б";
  const units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  const formatted =
    unit === 0 ? Math.round(value).toString() : value >= 100 ? value.toFixed(0) : value.toFixed(1);
  return `${formatted.replace(".", ",")} ${units[unit]}`;
}

export function formatDate(iso: string | null | undefined): string {
  if (!iso) return "—";
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return iso;
  return new Intl.DateTimeFormat("ru-RU", {
    day: "2-digit",
    month: "2-digit",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit",
  }).format(date);
}

export interface TreemapRect {
  node: TreemapNode;
  x: number;
  y: number;
  w: number;
  h: number;
}

/**
 * Simple squarified treemap layout returning normalized pixel rectangles.
 */
export function layoutTreemap(
  items: TreemapNode[],
  x: number,
  y: number,
  width: number,
  height: number,
): TreemapRect[] {
  const valid = items.filter((n) => n.sizeBytes > 0);
  if (valid.length === 0 || width <= 0 || height <= 0) return [];

  const total = valid.reduce((sum, n) => sum + n.sizeBytes, 0);
  if (total <= 0) return [];

  const rects: TreemapRect[] = [];
  squarify(
    valid.map((node) => ({
      node,
      area: (node.sizeBytes / total) * width * height,
    })),
    [],
    { x, y, w: width, h: height },
    rects,
  );
  return rects;
}

interface AreaNode {
  node: TreemapNode;
  area: number;
}

interface Box {
  x: number;
  y: number;
  w: number;
  h: number;
}

function squarify(
  remaining: AreaNode[],
  row: AreaNode[],
  box: Box,
  out: TreemapRect[],
) {
  if (remaining.length === 0) {
    layoutRow(row, box, out);
    return;
  }

  const shortSide = Math.min(box.w, box.h);
  if (shortSide <= 0) return;

  const next = remaining[0];
  if (row.length === 0) {
    squarify(remaining.slice(1), [next], box, out);
    return;
  }

  const currentWorst = worstRatio(row, shortSide);
  const nextRow = [...row, next];
  const nextWorst = worstRatio(nextRow, shortSide);

  if (nextWorst <= currentWorst) {
    squarify(remaining.slice(1), nextRow, box, out);
  } else {
    const rest = layoutRow(row, box, out);
    squarify(remaining, [], rest, out);
  }
}

function worstRatio(row: AreaNode[], shortSide: number): number {
  const sum = row.reduce((s, r) => s + r.area, 0);
  const maxArea = Math.max(...row.map((r) => r.area));
  const minArea = Math.min(...row.map((r) => r.area));
  if (sum <= 0 || minArea <= 0 || shortSide <= 0) return Infinity;
  const s2 = shortSide * shortSide;
  return Math.max((s2 * maxArea) / (sum * sum), (sum * sum) / (s2 * minArea));
}

function layoutRow(row: AreaNode[], box: Box, out: TreemapRect[]): Box {
  if (row.length === 0) return box;
  const sum = row.reduce((s, r) => s + r.area, 0);

  if (box.w >= box.h) {
    const rowWidth = box.h > 0 ? sum / box.h : 0;
    let cy = box.y;
    for (const item of row) {
      const rh = rowWidth > 0 ? item.area / rowWidth : 0;
      out.push({ node: item.node, x: box.x, y: cy, w: rowWidth, h: rh });
      cy += rh;
    }
    return { x: box.x + rowWidth, y: box.y, w: Math.max(0, box.w - rowWidth), h: box.h };
  }

  const rowHeight = box.w > 0 ? sum / box.w : 0;
  let cx = box.x;
  for (const item of row) {
    const rw = rowHeight > 0 ? item.area / rowHeight : 0;
    out.push({ node: item.node, x: cx, y: box.y, w: rw, h: rowHeight });
    cx += rw;
  }
  return { x: box.x, y: box.y + rowHeight, w: box.w, h: Math.max(0, box.h - rowHeight) };
}
