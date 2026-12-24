function localize(locale, zh, en) {
  return locale && String(locale).toLowerCase().startsWith("en") ? en : zh;
}

function median(values) {
  if (!values.length) return 0;
  const sorted = [...values].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return sorted.length % 2 === 0 ? (sorted[mid - 1] + sorted[mid]) / 2 : sorted[mid];
}

function normalizeBlocks(blocks) {
  if (!Array.isArray(blocks)) return [];
  const out = [];
  for (const raw of blocks) {
    if (!raw) continue;
    const text = String(raw.text ?? "").trim();
    if (!text) continue;
    const x = Number(raw.x) || 0;
    const y = Number(raw.y) || 0;
    const width = Math.max(1, Number(raw.width) || 0);
    const height = Math.max(1, Number(raw.height) || 16);
    out.push({
      x,
      y,
      width,
      height,
      cx: x + width / 2,
      cy: y + height / 2,
      text
    });
  }
  return out;
}

function clusterRows(blocks) {
  const sorted = [...blocks].sort((a, b) => (a.cy - b.cy) || (a.x - b.x));
  const rowClusters = [];

  for (const blk of sorted) {
    const last = rowClusters[rowClusters.length - 1];
    if (last) {
      const tol = Math.max(10, Math.min(last.avgH, blk.height) * 0.55);
      if (Math.abs(last.avgY - blk.cy) <= tol) {
        last.cells.push(blk);
        const count = last.cells.length;
        last.avgY = (last.avgY * (count - 1) + blk.cy) / count;
        last.avgH = (last.avgH * (count - 1) + blk.height) / count;
        continue;
      }
    }
    rowClusters.push({ avgY: blk.cy, avgH: blk.height, cells: [blk] });
  }

  for (const row of rowClusters) {
    row.cells.sort((a, b) => a.x - b.x);
  }
  return rowClusters;
}

function clusterColumns(blocks) {
  const widths = blocks.map((b) => b.width).filter((w) => w > 1);
  const medW = widths.length ? median(widths) : 60;
  const colTol = Math.max(24, Math.min(120, medW * 0.55));

  const sortedX = [...blocks].sort((a, b) => a.cx - b.cx);
  const colCenters = [];

  for (const blk of sortedX) {
    let best = null;
    let bestDist = Infinity;
    for (const col of colCenters) {
      const dist = Math.abs(col.center - blk.cx);
      if (dist < bestDist) {
        bestDist = dist;
        best = col;
      }
    }
    if (best && bestDist <= colTol) {
      best.count += 1;
      best.center = best.center + (blk.cx - best.center) / best.count;
    } else {
      colCenters.push({ center: blk.cx, count: 1 });
    }
  }

  colCenters.sort((a, b) => a.center - b.center);
  return colCenters.map((c) => c.center);
}

function blocksToRows(blocks) {
  const normalized = normalizeBlocks(blocks);
  if (normalized.length === 0) return [];

  const rowClusters = clusterRows(normalized);
  const colCenters = clusterColumns(normalized);
  const numCols = Math.max(1, colCenters.length);

  return rowClusters.map((row) => {
    const line = new Array(numCols).fill("");
    for (const cell of row.cells) {
      let colIdx = 0;
      let bestDist = Infinity;
      for (let i = 0; i < numCols; i += 1) {
        const dist = Math.abs(colCenters[i] - cell.cx);
        if (dist < bestDist) {
          bestDist = dist;
          colIdx = i;
        }
      }
      line[colIdx] = line[colIdx] ? `${line[colIdx]} ${cell.text}` : cell.text;
    }
    return line;
  });
}

function toTsv(rows) {
  return rows
    .map((r) => r.map((c) => String(c ?? "").replace(/[\t\r\n]+/g, " ")).join("\t"))
    .join("\n");
}

function escapeCsvCell(value) {
  const str = String(value ?? "");
  if (/[",\r\n]/.test(str)) {
    return `"${str.replace(/"/g, '""')}"`;
  }
  return str;
}

function toCsv(rows) {
  return rows.map((r) => r.map(escapeCsvCell).join(",")).join("\n");
}

function escapeHtml(value) {
  return String(value ?? "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;");
}

function toHtml(rows) {
  if (rows.length === 0) return "";
  const cellStyle = "border:1px solid #d0d7de;padding:6px 10px;text-align:left;";
  const headerCells = rows[0]
    .map((c) => `<th style="${cellStyle}background:#f6f8fa;font-weight:600;">${escapeHtml(c)}</th>`)
    .join("");
  const bodyRows = rows.slice(1)
    .map((r) => `<tr>${r.map((c) => `<td style="${cellStyle}">${escapeHtml(c)}</td>`).join("")}</tr>`)
    .join("");
  return `<table style="border-collapse:collapse;font-size:13px;line-height:1.4;"><thead><tr>${headerCells}</tr></thead><tbody>${bodyRows}</tbody></table>`;
}

function escapeMdCell(value) {
  return String(value ?? "").replace(/\r?\n/g, " ").replace(/\|/g, "\\|");
}

function toMarkdown(rows) {
  if (rows.length === 0) return "";
  const header = rows[0].map(escapeMdCell);
  const sep = header.map(() => "---");
  const body = rows.slice(1).map((r) => r.map(escapeMdCell));
  return [header, sep, ...body].map((r) => `| ${r.join(" | ")} |`).join("\n");
}

const plugin = {
  async init() {
    return { ok: true, capabilities: ["command", "settingsAction"] };
  },

  async invokeCommand(params, host) {
    const locale = params && params.locale;
    const settings = (params && params.settings) || {};
    if (!host || typeof host.captureTable !== "function") {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "表格识别", "Table OCR"),
          body: localize(locale, "当前宿主不支持表格截图接口。", "Table capture is not available in this host."),
          isError: true
        }
      };
    }

    const capture = await host.captureTable();
    if (!capture || capture.canceled) return {};

    const rows = blocksToRows(capture.blocks || []);
    if (rows.length === 0) {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "表格识别", "Table OCR"),
          body: localize(locale, "未识别到有效的表格内容。", "No table content detected."),
          isError: false
        }
      };
    }

    const tsv = toTsv(rows);
    const html = toHtml(rows);
    const csv = toCsv(rows);
    const md = toMarkdown(rows);

    const autoCopy = settings.autoCopy !== false;
    const autoCopyFormat = String(settings.autoCopyFormat ?? "tsv").toLowerCase() === "html" ? "html" : "tsv";
    const columnCount = rows.reduce((max, r) => Math.max(max, r.length), 0);
    let autoCopiedFormat = "";
    if (autoCopy && columnCount >= 2 && typeof host.setClipboardTable === "function") {
      await host.setClipboardTable(tsv, autoCopyFormat === "html" ? html : null);
      autoCopiedFormat = autoCopyFormat === "html" ? "HTML" : "TSV";
    }

    const rawText = rows.map((r) => r.join("  ")).join("\n");

    return {
      ui: {
        type: "table",
        title: localize(locale, "表格识别", "Table OCR"),
        columns: rows[0] || [],
        rows: rows.slice(1),
        allRows: rows.map((r) => [...r]),
        rawText,
        autoCopiedFormat,
        actions: [
          { id: "copy-tsv", label: localize(locale, "复制 TSV", "Copy TSV"), copyText: tsv },
          { id: "copy-html", label: localize(locale, "复制 HTML", "Copy HTML"), copyText: html },
          { id: "copy-csv", label: localize(locale, "复制 CSV", "Copy CSV"), copyText: csv },
          { id: "copy-md", label: localize(locale, "复制 Markdown", "Copy Markdown"), copyText: md }
        ]
      }
    };
  },

  async settingsAction(params) {
    const locale = params && params.locale;
    const actionId = params && params.actionId;
    if (actionId === "download-model") {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "模型包管理", "Model Package"),
          body: localize(
            locale,
            "跨平台 JS 运行时暂不支持直接下载原生 ONNX 模型；当前自动使用高精度坐标聚类重建表格。",
            "Direct ONNX model download is not yet available in the cross-platform JS runtime. Coordinate clustering is active."
          ),
          isError: false
        }
      };
    }
    if (actionId === "open-model-dir") {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "本地模型目录", "Local Model Folder"),
          body: localize(
            locale,
            "模型目录由宿主原生扩展管理；跨平台模式无需额外模型文件。",
            "The model folder is managed by the native host extension; no external model file is required in cross-platform mode."
          ),
          isError: false
        }
      };
    }
    return {};
  }
};

globalThis.__snapfindPlugin = plugin;
globalThis.handleRpc = async (method, params = {}) => {
  const host = globalThis.__snapfindHost;
  switch (method) {
    case "plugin.init": return plugin.init();
    case "plugin.activate":
    case "plugin.deactivate":
    case "plugin.dispose": return { ok: true };
    case "command.invoke":
    case "hotkey.invoke": return plugin.invokeCommand(params, host);
    case "settings.action": return plugin.settingsAction(params);
    default: return {};
  }
};

export default plugin;
