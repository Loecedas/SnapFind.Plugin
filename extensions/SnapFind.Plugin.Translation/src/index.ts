function localize(locale, zh, en) {
  return locale && String(locale).toLowerCase().startsWith("en") ? en : zh;
}

const LANGUAGE_NAMES = {
  "zh-CN": "Simplified Chinese",
  "en-US": "English",
  "ja-JP": "Japanese",
  "ko-KR": "Korean",
  "fr-FR": "French",
  "de-DE": "German",
  "es-ES": "Spanish",
  "ru-RU": "Russian"
};

const PROVIDER_PRESETS = {
  openai: {
    baseUrl: "https://api.openai.com/v1",
    model: "gpt-4o-mini",
    requiresKey: true
  },
  deepseek: {
    baseUrl: "https://api.deepseek.com/v1",
    model: "deepseek-chat",
    requiresKey: true
  },
  qwen: {
    baseUrl: "https://dashscope.aliyuncs.com/compatible-mode/v1",
    model: "qwen-plus",
    requiresKey: true
  },
  zhipu: {
    baseUrl: "https://open.bigmodel.cn/api/paas/v4",
    model: "glm-4-flash",
    requiresKey: true
  },
  ollama: {
    baseUrl: "http://localhost:11434/v1",
    model: "qwen2.5:7b",
    requiresKey: false
  },
  custom: {
    baseUrl: "",
    model: "",
    requiresKey: true
  }
};

function normalizeBaseUrl(rawUrl) {
  return String(rawUrl ?? "").trim().replace(/\/+$/, "");
}

const KNOWN_PRESET_URLS = new Set(
  Object.values(PROVIDER_PRESETS).map((p) => normalizeBaseUrl(p.baseUrl)).filter(Boolean)
);
const KNOWN_PRESET_MODELS = new Set(
  Object.values(PROVIDER_PRESETS).map((p) => String(p.model || "").trim()).filter(Boolean)
);

function resolveProviderConfig(settings) {
  const safe = settings && typeof settings === "object" ? settings : {};
  const providerKey = String(safe.provider ?? "deepseek").trim().toLowerCase();
  const preset = PROVIDER_PRESETS[providerKey] || PROVIDER_PRESETS.openai;

  const userBaseUrl = normalizeBaseUrl(safe.apiBaseUrl);
  const userModel = String(safe.model ?? "").trim();
  const apiKey = String(safe.apiKey ?? "").trim();
  const targetCode = String(safe.targetLanguage ?? "zh-CN").trim() || "zh-CN";

  const otherPresetUrls = new Set(
    Object.entries(PROVIDER_PRESETS)
      .filter(([k]) => k !== providerKey)
      .map(([, p]) => normalizeBaseUrl(p.baseUrl))
      .filter(Boolean)
  );
  const otherPresetModels = new Set(
    Object.entries(PROVIDER_PRESETS)
      .filter(([k]) => k !== providerKey)
      .map(([, p]) => String(p.model || "").trim())
      .filter(Boolean)
  );

  const usePresetBaseUrl = !userBaseUrl || (providerKey !== "openai" && KNOWN_PRESET_URLS.has(userBaseUrl) && otherPresetUrls.has(userBaseUrl));
  const usePresetModel = !userModel || (providerKey !== "openai" && KNOWN_PRESET_MODELS.has(userModel) && otherPresetModels.has(userModel));

  const baseUrl = usePresetBaseUrl ? preset.baseUrl : userBaseUrl;
  const model = usePresetModel ? (preset.model || "gpt-4o-mini") : userModel;

  return {
    provider: PROVIDER_PRESETS[providerKey] ? providerKey : "custom",
    baseUrl,
    model,
    apiKey,
    requiresKey: preset.requiresKey,
    targetCode,
    targetName: LANGUAGE_NAMES[targetCode] || targetCode
  };
}

async function translateText(text, settings, host) {
  const cfg = resolveProviderConfig(settings);
  if (!cfg.baseUrl) {
    return { ok: false, error: "missing_base_url", translated: "" };
  }
  if (cfg.requiresKey && !cfg.apiKey) {
    return { ok: false, error: "missing_api_key", translated: "" };
  }
  if (!host || typeof host.httpFetch !== "function") {
    return { ok: false, error: "http_unavailable", translated: "" };
  }

  const headers = { "Content-Type": "application/json" };
  if (cfg.apiKey) {
    headers["Authorization"] = `Bearer ${cfg.apiKey}`;
  }

  let resp;
  try {
    resp = await host.httpFetch({
      url: `${cfg.baseUrl}/chat/completions`,
      method: "POST",
      timeoutMs: 20000,
      headers,
      body: JSON.stringify({
        model: cfg.model,
        temperature: 0.2,
        messages: [
          {
            role: "system",
            content: `Translate the user text accurately into ${cfg.targetName}. Return only the translation without explanations.`
          },
          { role: "user", content: text }
        ]
      })
    });
  } catch (err) {
    return { ok: false, error: String(err && err.message ? err.message : err), translated: "" };
  }

  if (!resp || !resp.ok) {
    const status = resp && typeof resp.status === "number" ? resp.status : 0;
    const msg = (resp && resp.error) ? String(resp.error) : `HTTP ${status}`;
    return { ok: false, error: msg, translated: "" };
  }

  const rawBody = String(resp.body ?? "").trim();
  if (!rawBody) {
    return { ok: false, error: "empty_response", translated: "" };
  }

  try {
    const json = JSON.parse(rawBody);
    const content = json && json.choices && json.choices[0] && json.choices[0].message && json.choices[0].message.content;
    const translated = String(content ?? "").trim();
    if (!translated) {
      return { ok: false, error: "empty_response", translated: "" };
    }
    return { ok: true, error: "", translated };
  } catch (err) {
    return { ok: false, error: `invalid_json: ${err && err.message ? err.message : err}`, translated: "" };
  }
}

function formatError(errorCode, locale) {
  switch (errorCode) {
    case "missing_api_key":
      return localize(locale, "请在插件设置中填写 API Key。", "Please configure your API Key in plugin settings.");
    case "missing_base_url":
      return localize(locale, "请在插件设置中填写 API Base URL。", "Please configure your API Base URL in plugin settings.");
    case "empty_response":
      return localize(locale, "服务返回了空响应。", "The provider returned an empty response.");
    case "http_unavailable":
      return localize(locale, "当前宿主不支持网络请求。", "Network requests are unavailable in this host.");
    default:
      return localize(locale, `翻译失败：${errorCode}`, `Translation failed: ${errorCode}`);
  }
}

function buildResultResponse(outcome, locale) {
  if (!outcome.ok) {
    return {
      ui: {
        type: "inline_card",
        title: localize(locale, "智能翻译", "Translation"),
        body: formatError(outcome.error, locale),
        copyable: false,
        actions: [
          {
            id: "open-plugin-settings",
            label: localize(locale, "打开翻译设置", "Open Translation Settings"),
            labelEn: "Open Translation Settings"
          }
        ]
      }
    };
  }
  return {
    ui: {
      type: "result_panel",
      title: localize(locale, "翻译结果", "Translation"),
      text: outcome.translated,
      actions: [
        { id: "copy", label: localize(locale, "复制译文", "Copy"), copyText: outcome.translated }
      ]
    }
  };
}

const plugin = {
  async init() {
    return { ok: true, capabilities: ["textTransform", "command", "settingsAction"] };
  },

  async onText(params, host) {
    const text = String(params && params.text ? params.text : "").trim();
    const settings = (params && params.settings) || {};
    if (!text || settings.autoTranslate === false) return {};
    const outcome = await translateText(text, settings, host);
    if (!outcome.ok && (outcome.error === "missing_api_key" || outcome.error === "missing_base_url")) {
      return {};
    }
    return buildResultResponse(outcome, params && params.locale);
  },

  async invokeHotkey(params, host) {
    const locale = params && params.locale;
    let clip = "";
    if (host && typeof host.getClipboardText === "function") {
      try {
        clip = String((await host.getClipboardText()) ?? "").trim();
      } catch {
        clip = "";
      }
    }
    if (!clip) {
      return {
        ui: {
          type: "toast",
          title: localize(locale, "智能翻译", "Translation"),
          body: localize(locale, "剪贴板为空，请先复制需要翻译的文本。", "Clipboard is empty. Copy text first to translate."),
          isError: false
        }
      };
    }
    const outcome = await translateText(clip, (params && params.settings) || {}, host);
    return buildResultResponse(outcome, locale);
  },

  async settingsAction(params, host) {
    const locale = params && params.locale;
    if (params && params.actionId === "test-connection") {
      const outcome = await translateText("Hello", (params && params.settings) || {}, host);
      return {
        ui: {
          type: "toast",
          title: localize(locale, "智能翻译", "Translation"),
          body: outcome.ok
            ? localize(locale, `连接成功：${outcome.translated}`, `Connected: ${outcome.translated}`)
            : formatError(outcome.error, locale),
          isError: !outcome.ok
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
    case "plugin.dispose":
    case "event.notify": return { ok: true };
    case "result.onText": return plugin.onText(params, host);
    case "settings.action": return plugin.settingsAction(params, host);
    case "hotkey.invoke":
    case "command.invoke": return plugin.invokeHotkey(params, host);
    default: return {};
  }
};

export default plugin;
