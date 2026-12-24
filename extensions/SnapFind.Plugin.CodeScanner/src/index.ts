function localize(locale, zh, en) {
  return locale && String(locale).toLowerCase().startsWith("en") ? en : zh;
}

function unescapeWifiValue(value) {
  return String(value ?? "").replace(/\\([;,:\\])/g, "$1");
}

function parseWifiFields(raw) {
  const body = raw.slice(5).replace(/;;\s*$/, "");
  const fields = {};
  let key = "";
  let val = "";
  let readingKey = true;
  for (let i = 0; i < body.length; i += 1) {
    const ch = body[i];
    if (ch === "\\" && i + 1 < body.length) {
      if (readingKey) key += body[i + 1];
      else val += "\\" + body[i + 1];
      i += 1;
      continue;
    }
    if (readingKey && ch === ":") {
      readingKey = false;
      continue;
    }
    if (!readingKey && ch === ";") {
      if (key) fields[key.toUpperCase()] = unescapeWifiValue(val);
      key = "";
      val = "";
      readingKey = true;
      continue;
    }
    if (readingKey) key += ch;
    else val += ch;
  }
  if (key) fields[key.toUpperCase()] = unescapeWifiValue(val);
  return fields;
}

function parseQueryString(qs) {
  const out = {};
  if (!qs) return out;
  for (const part of qs.split("&")) {
    if (!part) continue;
    const eq = part.indexOf("=");
    const k = eq >= 0 ? part.slice(0, eq) : part;
    const v = eq >= 0 ? part.slice(eq + 1) : "";
    try {
      out[decodeURIComponent(k).toLowerCase()] = decodeURIComponent(v.replace(/\+/g, " "));
    } catch {
      out[k.toLowerCase()] = v;
    }
  }
  return out;
}

function safeDecodeUri(str) {
  try {
    return decodeURIComponent(str);
  } catch {
    return str;
  }
}

function parseVCard(value, locale) {
  const lines = value.split(/\r?\n/);
  let fullName = "";
  let structuredName = "";
  const phones = [];
  const emails = [];
  let org = "";

  for (const rawLine of lines) {
    const line = rawLine.trim();
    const colonIdx = line.indexOf(":");
    if (colonIdx <= 0) continue;
    const prop = line.slice(0, colonIdx).toUpperCase().split(";")[0];
    const propVal = line.slice(colonIdx + 1).trim();
    if (!propVal) continue;
    if (prop === "FN") fullName = propVal;
    else if (prop === "N") structuredName = propVal.split(";").filter(Boolean).join(" ");
    else if (prop === "TEL") phones.push(propVal);
    else if (prop === "EMAIL") emails.push(propVal);
    else if (prop === "ORG") org = propVal.replace(/;/g, " ");
  }

  const name = fullName || structuredName;
  const parts = [];
  if (name) parts.push(`${localize(locale, "姓名", "Name")}: ${name}`);
  if (org) parts.push(`${localize(locale, "组织", "Org")}: ${org}`);
  if (phones.length) parts.push(`${localize(locale, "电话", "Phone")}: ${phones.join(", ")}`);
  if (emails.length) parts.push(`${localize(locale, "邮箱", "Email")}: ${emails.join(", ")}`);

  return {
    kind: localize(locale, "电子名片 (vCard)", "vCard Contact"),
    summary: parts.length ? parts.join("\n") : value,
    raw: value
  };
}

function parseOtp(value, locale) {
  const match = value.match(/^otpauth:\/\/([^/?#]+)\/([^?#]*)(?:\?([^#]*))?/i);
  if (!match) return null;
  const otpType = (match[1] || "totp").toUpperCase();
  const label = safeDecodeUri(match[2] || "");
  const query = parseQueryString(match[3] || "");

  let issuer = query.issuer || "";
  let account = label;
  const sep = label.indexOf(":");
  if (sep >= 0) {
    if (!issuer) issuer = label.slice(0, sep).trim();
    account = label.slice(sep + 1).trim();
  }

  const parts = [`${localize(locale, "类型", "Type")}: ${otpType}`];
  if (issuer) parts.push(`${localize(locale, "发行方", "Issuer")}: ${issuer}`);
  if (account) parts.push(`${localize(locale, "账号", "Account")}: ${account}`);
  if (query.digits) parts.push(`${localize(locale, "位数", "Digits")}: ${query.digits}`);

  return {
    kind: localize(locale, "两步验证令牌 (OTP)", "OTP Token"),
    summary: parts.join("\n"),
    raw: value
  };
}

function parseMailto(value, locale) {
  const rest = value.slice(7);
  const qIdx = rest.indexOf("?");
  const to = safeDecodeUri(qIdx >= 0 ? rest.slice(0, qIdx) : rest).trim();
  const query = parseQueryString(qIdx >= 0 ? rest.slice(qIdx + 1) : "");
  const parts = [];
  if (to) parts.push(`${localize(locale, "收件人", "To")}: ${to}`);
  if (query.subject) parts.push(`${localize(locale, "主题", "Subject")}: ${query.subject}`);
  if (query.body) parts.push(`${localize(locale, "正文", "Body")}: ${query.body}`);
  return {
    kind: localize(locale, "电子邮件 (mailto)", "Email (mailto)"),
    summary: parts.length ? parts.join("\n") : value,
    raw: value
  };
}

function parsePayload(text, locale) {
  const value = String(text ?? "").trim();
  if (!value) return null;

  if (/^https?:\/\//i.test(value)) {
    return {
      kind: localize(locale, "网页链接 (URL)", "URL"),
      summary: value,
      raw: value
    };
  }

  if (/^WIFI:/i.test(value)) {
    const f = parseWifiFields(value);
    const parts = [];
    if (f.S) parts.push(`SSID: ${f.S}`);
    if (f.T) parts.push(`${localize(locale, "加密", "Security")}: ${f.T}`);
    if (f.P) parts.push(`${localize(locale, "密码", "Password")}: ${f.P}`);
    if (f.H && f.H.toLowerCase() === "true") parts.push(localize(locale, "隐藏网络: 是", "Hidden: Yes"));
    return {
      kind: localize(locale, "Wi-Fi 配置", "Wi-Fi"),
      summary: parts.length ? parts.join("\n") : value,
      raw: value
    };
  }

  if (/^BEGIN:VCARD/i.test(value)) {
    return parseVCard(value, locale);
  }

  if (/^otpauth:\/\//i.test(value)) {
    return parseOtp(value, locale);
  }

  if (/^mailto:/i.test(value)) {
    return parseMailto(value, locale);
  }

  if (/^tel:/i.test(value)) {
    const phone = safeDecodeUri(value.slice(4)).trim();
    return {
      kind: localize(locale, "电话号码", "Phone"),
      summary: phone ? `${localize(locale, "号码", "Number")}: ${phone}` : value,
      raw: value
    };
  }

  return null;
}

function extractBarcodeList(decoded) {
  if (!decoded || !Array.isArray(decoded.barcodes)) return [];
  return decoded.barcodes.map((b) => String(b ?? "").trim()).filter(Boolean);
}

function formatBarcodesText(barcodes, smart, locale) {
  return barcodes
    .map((b) => {
      const parsed = smart ? parsePayload(b, locale) : null;
      return parsed ? `${parsed.kind}\n${parsed.summary}` : b;
    })
    .join("\n\n");
}

const plugin = {
  async init() {
    return { ok: true, capabilities: ["ocrPreProcessor", "textTransform", "settingsAction", "resultAction"] };
  },

  async preProcessOcr(params, host) {
    const settings = (params && params.settings) || {};
    if (settings.enablePreProcessor === false) {
      return { handled: false };
    }
    if (!host || typeof host.decodeBarcode !== "function") {
      return { handled: false };
    }
    try {
      const imageBase64 = (params && (params.pngBase64 || params.imageBase64)) || "";
      const req = {
        imageBase64,
        pngBase64: imageBase64,
        enhanceDecode: settings.enhanceDecode !== false
      };
      if (params && params.imagePath) req.imagePath = params.imagePath;
      const decoded = await host.decodeBarcode(req);
      const barcodes = extractBarcodeList(decoded);
      if (decoded && decoded.handled && (barcodes.length > 0 || decoded.text)) {
        const smart = settings.smartFormat !== false;
        const locale = params && params.locale;
        if (barcodes.length > 0) {
          return { handled: true, text: formatBarcodesText(barcodes, smart, locale) };
        }
        const text = String(decoded.text).trim();
        const parsed = smart ? parsePayload(text, locale) : null;
        return {
          handled: true,
          text: parsed ? `${parsed.kind}\n${parsed.summary}` : text
        };
      }
    } catch {
      return { handled: false };
    }
    return { handled: false };
  },

  async onText(params) {
    const settings = (params && params.settings) || {};
    const locale = params && params.locale;
    const raw = String(params && params.text ? params.text : "").trim();
    if (!raw) return {};

    const parsed = parsePayload(raw, locale);
    if (!parsed) return {};

    const smartFormat = settings.smartFormat !== false;
    return {
      ui: {
        type: "inline_card",
        title: parsed.kind,
        body: smartFormat ? parsed.summary : parsed.raw,
        copyable: true
      }
    };
  },

  async settingsAction(params, host) {
    const locale = params && params.locale;
    if (params && params.actionId === "scan-clipboard") {
      const settings = (params && params.settings) || {};
      if (!host || typeof host.decodeBarcode !== "function") {
        return {
          ui: {
            type: "toast",
            title: localize(locale, "二维码与条码", "Code Scanner"),
            body: localize(locale, "当前宿主不支持剪贴板图片解码。", "Clipboard image decoding is not supported by this host."),
            isError: true
          }
        };
      }
      try {
        const decoded = await host.decodeBarcode({
          fromClipboard: true,
          enhanceDecode: settings.enhanceDecode !== false
        });
        const barcodes = extractBarcodeList(decoded);
        if (decoded && decoded.handled && (barcodes.length > 0 || decoded.text)) {
          const smart = settings.smartFormat !== false;
          if (barcodes.length > 0) {
            const singleParsed = barcodes.length === 1 && smart ? parsePayload(barcodes[0], locale) : null;
            return {
              ui: {
                type: "inline_card",
                title: singleParsed ? singleParsed.kind : localize(locale, "二维码与条码", "Code Scanner"),
                body: formatBarcodesText(barcodes, smart, locale),
                copyable: true
              }
            };
          }
          const raw = String(decoded.text).trim().split(/\r?\n/)[0];
          const parsed = smart ? parsePayload(raw, locale) : null;
          return {
            ui: {
              type: "inline_card",
              title: parsed ? parsed.kind : localize(locale, "二维码与条码", "Code Scanner"),
              body: smart && parsed ? parsed.summary : raw,
              copyable: true
            }
          };
        }
      } catch {
        // fall through to toast
      }
      return {
        ui: {
          type: "toast",
          title: localize(locale, "二维码与条码", "Code Scanner"),
          body: localize(locale, "剪贴板中没有识别到二维码或条码", "No QR code or barcode found in clipboard"),
          isError: false
        }
      };
    }
    return {};
  },

  async getResultActions(params) {
    const settings = (params && params.settings) || {};
    if (settings.showQrAction === false) return [];
    const text = String(params?.text ?? "").trim();
    if (!text) return [];
    return [
      {
        id: "generate-qr",
        label: localize(params?.locale, "生成二维码", "Generate QR"),
        labelEn: "Generate QR",
        style: "secondary"
      }
    ];
  },

  async invokeResultAction(params, host) {
    const locale = params && params.locale;
    const rawText = String(params?.text ?? "").trim();
    if (params && params.actionId === "generate-qr" && rawText) {
      return {
        ui: {
          type: "qr",
          title: localize(locale, "生成二维码", "QR Code"),
          text: rawText,
          correctionLevel: "M",
          copyable: true,
          actions: [
            { id: "copy", label: localize(locale, "复制内容", "Copy"), labelEn: "Copy", copyText: rawText }
          ]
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
    case "ocr.preprocess": return plugin.preProcessOcr(params, host);
    case "result.onText": return plugin.onText(params);
    case "settings.action": return plugin.settingsAction(params, host);
    case "result.actions": return await plugin.getResultActions(params);
    case "result.action": return await plugin.invokeResultAction(params, host);
    case "hotkey.invoke":
      return {
        ui: {
          type: "toast",
          title: localize(params && params.locale, "二维码与条码", "Code Scanner"),
          body: localize(params && params.locale, "请框选包含二维码或条码的区域进行识别。", "Select a region containing a QR code or barcode to scan.")
        }
      };
    default: return {};
  }
};

export default plugin;
