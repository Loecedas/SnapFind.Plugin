function localize(locale, zh, en) {
  return locale && String(locale).toLowerCase().startsWith("en") ? en : zh;
}

const plugin = {
  async init() {
    return { ok: true, capabilities: ["command"] };
  },

  async invokeCommand(params, host) {
    const locale = params && params.locale;
    const settings = (params && params.settings) || {};

    if (!host || typeof host.capture !== "function") {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "截图工坊", "SnapStudio"),
          body: localize(locale, "当前宿主不支持截图接口。", "Capture API is not available in this host."),
          isError: true
        }
      };
    }

    const res = await host.capture();
    if (!res || res.canceled) return {};

    const text = String(res.text ?? "").trim();
    const shouldAutoCopy = settings.autoCopyOnDoubleClick !== false;
    if (text && shouldAutoCopy && typeof host.setClipboardText === "function") {
      await host.setClipboardText(text);
    }

    const pngBase64 = String(res.pngBase64 ?? "");
    if (!text && !pngBase64) {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "截图工坊", "SnapStudio"),
          body: localize(locale, "截图已完成。", "Capture completed."),
          isError: false
        }
      };
    }

    return {
      ui: {
        type: "screenshot",
        title: localize(locale, "截图工坊", "SnapStudio"),
        text,
        pngBase64,
        actions: [
          { id: "copy-image", label: localize(locale, "复制图片", "Copy Image") },
          ...(text ? [{ id: "copy", label: localize(locale, "复制文本", "Copy Text"), copyText: text }] : [])
        ]
      }
    };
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
    default: return {};
  }
};

export default plugin;
