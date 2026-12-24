#!/usr/bin/env node
import fs from "node:fs";
import path from "node:path";
import { execFileSync } from "node:child_process";
import { verifyPluginDir } from "./test-plugin.mjs";

const targetDir = path.resolve(process.argv[2] || ".");
const checkSource = verifyPluginDir(targetDir, { requireDist: false });
if (!checkSource.ok) {
  for (const e of checkSource.errors) console.error(`[FAIL] ${e}`);
  process.exit(1);
}

const manifest = checkSource.manifest;
const entryOut = path.resolve(targetDir, manifest.entry);
const srcEntryTs = path.join(targetDir, "src", "index.ts");
const srcEntryJs = path.join(targetDir, "src", "index.js");
const srcEntry = fs.existsSync(srcEntryTs) ? srcEntryTs : srcEntryJs;

if (!fs.existsSync(srcEntry)) {
  console.error(`找不到插件源码入口: src/index.ts 或 src/index.js`);
  process.exit(1);
}

fs.mkdirSync(path.dirname(entryOut), { recursive: true });

function tryEsbuild() {
  try {
    execFileSync("esbuild", [srcEntry, "--bundle", "--format=iife", "--platform=neutral", "--target=es2022", `--outfile=${entryOut}`], {
      stdio: "pipe"
    });
    return true;
  } catch {
    return false;
  }
}

function stripTypesFallback(code) {
  // 轻量兜底：去除单行 import type / export default，生成可在 QuickJS-ng 中直接执行的代码
  let out = code
    .replace(/^\s*import\s+type\s+.*?;\s*$/gm, "")
    .replace(/^\s*export\s+default\s+[A-Za-z0-9_$]+\s*;?\s*$/gm, "");
  return `(function(){\n"use strict";\n${out}\n})();\n`;
}

if (!tryEsbuild()) {
  const source = fs.readFileSync(srcEntry, "utf8");
  const bundled = stripTypesFallback(source);
  fs.writeFileSync(entryOut, bundled, "utf8");
  console.log("[INFO] 未检测到 esbuild，已使用内置打包器生成 dist/index.js");
} else {
  console.log("[INFO] 已使用 esbuild 打包 dist/index.js");
}

const checkBuilt = verifyPluginDir(targetDir, { requireDist: true });
for (const w of checkBuilt.warns) console.log(`[WARN] ${w}`);
if (!checkBuilt.ok) {
  for (const e of checkBuilt.errors) console.error(`[FAIL] ${e}`);
  process.exit(1);
}

const releasesDir = path.join(targetDir, "releases");
fs.mkdirSync(releasesDir, { recursive: true });
const zipName = `${manifest.id}_v${manifest.version}.zip`;
const zipPath = path.join(releasesDir, zipName);
if (fs.existsSync(zipPath)) fs.unlinkSync(zipPath);

const pyScript = `
import os, sys, zipfile
root = sys.argv[1]
out_zip = sys.argv[2]
entry_rel = sys.argv[3].replace("\\\\", "/")
with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for rel in ["plugin.json", entry_rel, "README.md"]:
        p = os.path.join(root, rel)
        if os.path.isfile(p):
            zf.write(p, arcname=rel)
    assets = os.path.join(root, "assets")
    if os.path.isdir(assets):
        for dirpath, _, filenames in os.walk(assets):
            for fn in filenames:
                fp = os.path.join(dirpath, fn)
                arc = os.path.relpath(fp, root).replace("\\\\", "/")
                zf.write(fp, arcname=arc)
`;

try {
  execFileSync("python", ["-c", pyScript, targetDir, zipPath, manifest.entry], { stdio: "inherit" });
} catch {
  try {
    execFileSync("python3", ["-c", pyScript, targetDir, zipPath, manifest.entry], { stdio: "inherit" });
  } catch (err) {
    console.error("生成 zip 失败，请确保安装了 python/python3:", err.message);
    process.exit(1);
  }
}

console.log(`[ OK ] 已生成统一插件包: ${zipPath}`);
