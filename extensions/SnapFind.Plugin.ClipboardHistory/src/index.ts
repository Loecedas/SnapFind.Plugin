const STORAGE_KEY = "history_items";
const DEFAULT_RETENTION_DAYS = 7;
const DEFAULT_MAX_ITEMS = 500;
const DAY_MS = 24 * 60 * 60 * 1000;

function localize(locale, zh, en) {
  return locale && String(locale).toLowerCase().startsWith("en") ? en : zh;
}

function normalizeItem(raw) {
  if (!raw || typeof raw !== "object") return null;
  const text = String(raw.text ?? "");
  if (!text.trim()) return null;
  const createdAt = Number(raw.createdAt);
  return {
    id: String(raw.id ?? Date.now()),
    text,
    createdAt: Number.isFinite(createdAt) && createdAt > 0 ? createdAt : Date.now(),
    pinned: Boolean(raw.pinned)
  };
}

async function loadHistory(host) {
  if (!host || typeof host.storageGet !== "function") return [];
  try {
    const raw = await host.storageGet(STORAGE_KEY);
    const parsed = raw ? JSON.parse(raw) : [];
    if (!Array.isArray(parsed)) return [];
    return parsed.map(normalizeItem).filter(Boolean);
  } catch {
    return [];
  }
}

async function saveHistory(host, items) {
  if (!host || typeof host.storageSet !== "function") return;
  await host.storageSet(STORAGE_KEY, JSON.stringify(items));
}

function parsePositiveInt(value, fallback) {
  const n = Number.parseInt(String(value ?? ""), 10);
  return Number.isFinite(n) && n >= 0 ? n : fallback;
}

function pruneHistory(items, settings, nowMs) {
  const safe = settings && typeof settings === "object" ? settings : {};
  const retentionDays = parsePositiveInt(safe.retentionDays, DEFAULT_RETENTION_DAYS);
  const maxItems = parsePositiveInt(safe.maxItems, DEFAULT_MAX_ITEMS) || DEFAULT_MAX_ITEMS;

  const sorted = [...items].sort((a, b) => b.createdAt - a.createdAt);
  const cutoff = retentionDays > 0 ? nowMs - retentionDays * DAY_MS : 0;

  let kept = sorted.filter((item) => item.pinned || cutoff === 0 || item.createdAt >= cutoff);

  if (kept.length > maxItems) {
    const pinnedCount = kept.filter((i) => i.pinned).length;
    let remainingUnpinned = Math.max(0, maxItems - pinnedCount);
    const trimmed = [];
    for (const item of kept) {
      if (item.pinned) {
        trimmed.push(item);
      } else if (remainingUnpinned > 0) {
        trimmed.push(item);
        remainingUnpinned -= 1;
      }
    }
    kept = trimmed;
  }

  return {
    items: kept,
    removed: Math.max(0, items.length - kept.length)
  };
}

function makePreview(text) {
  const singleLine = String(text ?? "").replace(/\s+/g, " ").trim();
  const title = singleLine.length > 48 ? `${singleLine.slice(0, 48)}…` : singleLine;
  const subtitle = singleLine.length > 96 ? `${singleLine.slice(0, 96)}…` : singleLine;
  return { title, subtitle };
}

const plugin = {
  async init() {
    return { ok: true, capabilities: ["eventSink", "search", "command", "settingsAction"] };
  },

  async onEvent(params, host) {
    if (!params || params.event !== "TextCopied") return;
    const text = String(params.payload && params.payload.text ? params.payload.text : "").trim();
    if (!text) return;

    const now = Date.now();
    const existing = await loadHistory(host);
    const prevMatch = existing.find((i) => i.text === text);
    const newItem = {
      id: String(now),
      text,
      createdAt: now,
      pinned: prevMatch ? prevMatch.pinned : false
    };
    const merged = [newItem, ...existing.filter((i) => i.text !== text)];
    const { items } = pruneHistory(merged, params.settings, now);
    await saveHistory(host, items);
  },

  async search(params, host) {
    const q = String(params && params.query ? params.query : "").trim().toLowerCase();
    const items = await loadHistory(host);
    return items
      .sort((a, b) => b.createdAt - a.createdAt)
      .filter((i) => !q || i.text.toLowerCase().includes(q))
      .slice(0, 20)
      .map((i) => {
        const preview = makePreview(i.text);
        return {
          id: i.id,
          title: i.pinned ? `★ ${preview.title}` : preview.title,
          subtitle: preview.subtitle,
          text: i.text,
          copyText: i.text,
          pinned: i.pinned,
          createdAt: i.createdAt
        };
      });
  },

  async invokeList(params, host) {
    const locale = params && params.locale;
    const stored = await loadHistory(host);
    const { items: pruned, removed } = pruneHistory(stored, params && params.settings, Date.now());
    if (removed > 0 || pruned.length !== stored.length) {
      await saveHistory(host, pruned);
    }
    const items = await plugin.search({ query: "" }, host);
    return {
      ui: {
        type: "list",
        title: localize(locale, "剪贴板历史", "Clipboard History"),
        items,
        emptyText: localize(locale, "暂无剪贴板历史记录", "No clipboard history yet")
      }
    };
  },

  async itemAction(params, host) {
    const itemId = String((params && params.itemId) ?? "");
    const actionId = String((params && params.actionId) ?? "");
    const items = await loadHistory(host);
    let next = items;

    if (actionId === "toggle-star") {
      next = items.map((item) =>
        String(item.id) === itemId ? { ...item, pinned: !item.pinned } : item
      );
    } else if (actionId === "delete" || actionId === "ignore") {
      next = items.filter((item) => String(item.id) !== itemId);
    }

    await saveHistory(host, next);
    return plugin.invokeList(params || {}, host);
  },

  async settingsAction(params, host) {
    const locale = params && params.locale;
    const actionId = params && params.actionId;

    if (actionId === "cleanup-expired") {
      const items = await loadHistory(host);
      const { items: next, removed } = pruneHistory(items, params.settings, Date.now());
      await saveHistory(host, next);
      return {
        ui: {
          type: "toast",
          title: localize(locale, "剪贴板历史", "Clipboard History"),
          body: localize(locale, `已清理 ${removed} 条过期或超出上限的非收藏记录。`, `Cleaned ${removed} expired or over-limit unstarred item(s).`),
          isError: false
        }
      };
    }

    if (actionId === "clear-unpinned") {
      const items = await loadHistory(host);
      const kept = items.filter((i) => i.pinned);
      const removed = items.length - kept.length;
      await saveHistory(host, kept);
      return {
        ui: {
          type: "toast",
          title: localize(locale, "剪贴板历史", "Clipboard History"),
          body: localize(locale, `已清空 ${removed} 条未收藏记录（已保留 ${kept.length} 条收藏）。`, `Cleared ${removed} unstarred item(s) (${kept.length} starred kept).`),
          isError: false
        }
      };
    }

    if (actionId === "manage-ignored-apps") {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "忽略来源应用", "Ignored Source Apps"),
          body: localize(
            locale,
            "跨平台 JS 运行时暂不支持枚举本机运行进程；敏感密码管理器过滤需等待宿主原生接口提供。",
            "Enumerating running apps is not yet available in the cross-platform JS runtime. Sensitive source filtering awaits native host API support."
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
    case "event.notify": await plugin.onEvent(params, host); return { ok: true };
    case "search.query": return { items: await plugin.search(params, host) };
    case "settings.action": return plugin.settingsAction(params, host);
    case "list.itemAction": return plugin.itemAction(params, host);
    case "command.invoke":
    case "hotkey.invoke": return plugin.invokeList(params, host);
    default: return {};
  }
};

export default plugin;
