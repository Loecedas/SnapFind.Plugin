#!/usr/bin/env node
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, "..");

function parseArgs(argv) {
  const args = {};
  for (let i = 0; i < argv.length; i++) {
    const token = argv[i];
    if (token.startsWith("--")) {
      const key = token.slice(2);
      const next = argv[i + 1];
      if (!next || next.startsWith("--")) {
        args[key] = true;
      } else {
        args[key] = next;
        i++;
      }
    }
  }
  return args;
}

const args = parseArgs(process.argv.slice(2));
const rawName = String(args.name || "").trim();
if (!rawName || !/^[A-Za-z][A-Za-z0-9._-]*$/.test(rawName)) {
  console.error("Usage: node scripts/new-plugin.mjs --name MyPlugin [--zh 中文名] [--en EnglishName]");
  process.exit(1);
}

const pluginId = rawName.startsWith("SnapFind.Plugin.") ? rawName : `SnapFind.Plugin.${rawName}`;
const nameZh = String(args.zh || rawName);
const nameEn = String(args.en || rawName);
const templateDir = path.join(repoRoot, "templates", "plugin-starter-ts");
const targetDir = path.join(repoRoot, "extensions", pluginId);

if (fs.existsSync(targetDir)) {
  console.error(`Target already exists: ${targetDir}`);
  process.exit(1);
}

function copyDir(src, dst) {
  fs.mkdirSync(dst, { recursive: true });
  for (const entry of fs.readdirSync(src, { withFileTypes: true })) {
    const srcPath = path.join(src, entry.name);
    const dstPath = path.join(dst, entry.name);
    if (entry.isDirectory()) {
      copyDir(srcPath, dstPath);
    } else {
      let text = fs.readFileSync(srcPath, "utf8");
      text = text
        .replaceAll("SnapFind.Plugin.Starter", pluginId)
        .replaceAll("示例插件", nameZh)
        .replaceAll("Starter Plugin", nameEn)
        .replaceAll("snapfind-plugin-starter", pluginId.toLowerCase());
      fs.writeFileSync(dstPath, text, "utf8");
    }
  }
}

copyDir(templateDir, targetDir);
console.log(`Created cross-platform TS plugin at: ${targetDir}`);
