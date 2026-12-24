#!/usr/bin/env node
import fs from "node:fs";
import path from "node:path";

const KNOWN_PERMISSIONS = new Set([
  "hotkey",
  "clipboard",
  "config",
  "notifications",
  "network",
  "screenshot",
  "capture",
  "ocr",
  "ui",
  "search"
]);

const KNOWN_PLATFORMS = new Set(["windows", "macos"]);

const FORBIDDEN_PATTERNS = [
  { regex: /\bosascript\b/i, reason: "禁止直接调用 osascript" },
  { regex: /\bchild_process\b/, reason: "禁止引用 Node child_process" },
  { regex: /\brequire\s*\(\s*["'](fs|path|http|https|net|os|child_process)["']\s*\)/, reason: "禁止引用 Node 内置模块" },
  { regex: /\bif\s*\(\s*!?\s*(isWindows|isMac|isMacOS)\b/, reason: "禁止在插件代码中写平台分支" },
  { regex: /process\.platform/, reason: "禁止在插件代码中检测 process.platform" }
];

export function verifyPluginDir(pluginDir, options = { requireDist: true }) {
  const absDir = path.resolve(pluginDir);
  const errors = [];
  const warns = [];

  const manifestPath = path.join(absDir, "plugin.json");
  if (!fs.existsSync(manifestPath)) {
    errors.push("缺少 plugin.json");
    return { ok: false, errors, warns, manifest: null };
  }

  let manifest;
  try {
    manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8"));
  } catch (err) {
    errors.push(`plugin.json 不是合法 JSON: ${err.message}`);
    return { ok: false, errors, warns, manifest: null };
  }

  for (const field of ["id", "name", "version", "description", "entry"]) {
    if (!manifest[field] || typeof manifest[field] !== "string" || !manifest[field].trim()) {
      errors.push(`plugin.json 缺少必填字段: ${field}`);
    }
  }

  if (manifest.id && !/^[A-Za-z0-9][A-Za-z0-9._-]{1,95}$/.test(manifest.id)) {
    errors.push(`plugin.id 非法: ${manifest.id}`);
  }

  if (manifest.version && !/^\d+\.\d+\.\d+$/.test(manifest.version)) {
    errors.push(`version 必须为 x.y.z 格式，当前为: ${manifest.version}`);
  }

  if (manifest.apiVersion !== 5) {
    errors.push(`统一跨平台插件 apiVersion 必须为 5，当前为: ${manifest.apiVersion}`);
  }

  if (manifest.runtime !== "js") {
    errors.push(`统一跨平台插件 runtime 必须为 "js"，当前为: ${manifest.runtime}`);
  }

  if (!manifest.nameEn) warns.push("建议补充双语字段 nameEn");
  if (!manifest.descriptionEn) warns.push("建议补充双语字段 descriptionEn");
  if (Array.isArray(manifest.features) && manifest.features.length > 0 && !Array.isArray(manifest.featuresEn)) {
    warns.push("建议补充双语字段 featuresEn");
  }

  if (Array.isArray(manifest.platforms)) {
    for (const p of manifest.platforms) {
      if (!KNOWN_PLATFORMS.has(p)) {
        errors.push(`未知平台标识: ${p}`);
      }
    }
  }

  const perms = new Set(Array.isArray(manifest.permissions) ? manifest.permissions : []);
  for (const p of perms) {
    if (!KNOWN_PERMISSIONS.has(p)) {
      warns.push(`未知权限声明: ${p}`);
    }
  }

  if (Array.isArray(manifest.hotkeys) && manifest.hotkeys.length > 0 && !perms.has("hotkey")) {
    warns.push("声明了 hotkeys 但未声明 hotkey 权限");
  }

  if (manifest.entry) {
    const entryResolved = path.resolve(absDir, manifest.entry);
    if (!entryResolved.startsWith(absDir + path.sep)) {
      errors.push(`entry 路径越界: ${manifest.entry}`);
    } else if (!entryResolved.endsWith(".js")) {
      errors.push(`统一跨平台插件 entry 必须为 .js 文件: ${manifest.entry}`);
    } else if (options.requireDist && !fs.existsSync(entryResolved)) {
      errors.push(`入口文件不存在: ${manifest.entry}`);
    }
  }

  const scanTargets = [];
  const srcDir = path.join(absDir, "src");
  if (fs.existsSync(srcDir)) {
    const walk = (dir) => {
      for (const item of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, item.name);
        if (item.isDirectory()) walk(full);
        else if (/\.(ts|js|mjs)$/.test(item.name)) scanTargets.push(full);
      }
    };
    walk(srcDir);
  }
  if (options.requireDist && manifest.entry) {
    const entryPath = path.resolve(absDir, manifest.entry);
    if (fs.existsSync(entryPath) && !scanTargets.includes(entryPath)) {
      scanTargets.push(entryPath);
    }
  }

  for (const file of scanTargets) {
    const content = fs.readFileSync(file, "utf8");
    const rel = path.relative(absDir, file);
    for (const rule of FORBIDDEN_PATTERNS) {
      if (rule.regex.test(content)) {
        errors.push(`${rel}: ${rule.reason}`);
      }
    }
  }

  if (manifest.permissions && !perms.has("network")) {
    for (const file of scanTargets) {
      const content = fs.readFileSync(file, "utf8");
      if (content.includes("httpFetch")) {
        warns.push(`${path.relative(absDir, file)}: 调用了 httpFetch 但未声明 network 权限`);
      }
    }
  }

  return { ok: errors.length === 0, errors, warns, manifest };
}

if (process.argv[1] && path.resolve(process.argv[1]) === path.resolve(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, "$1"))) {
  const target = process.argv[2] || ".";
  const result = verifyPluginDir(target, { requireDist: !process.argv.includes("--source-only") });
  for (const w of result.warns) console.log(`[WARN] ${w}`);
  for (const e of result.errors) console.error(`[FAIL] ${e}`);
  if (result.ok) {
    console.log(`[ OK ] 插件静态体检通过 (${result.manifest?.id} v${result.manifest?.version})`);
    process.exit(0);
  }
  process.exit(1);
}
