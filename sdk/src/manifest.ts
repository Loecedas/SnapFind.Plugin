export type PluginPlatform = "windows" | "macos";

export type PluginPermission =
  | "hotkey"
  | "clipboard"
  | "config"
  | "notifications"
  | "network"
  | "screenshot"
  | "capture"
  | "ocr"
  | "ui"
  | "search";

export interface PluginHotkeyDeclaration {
  id: string;
  default?: string;
  description?: string;
  descriptionEn?: string;
}

export type PluginSettingType =
  | "bool"
  | "boolean"
  | "string"
  | "secret"
  | "number"
  | "select"
  | "list"
  | "section"
  | "action"
  | "path";

export interface PluginSettingDescriptor {
  key: string;
  type: PluginSettingType;
  title?: string;
  titleEn?: string;
  label?: string;
  labelEn?: string;
  description?: string;
  descriptionEn?: string;
  default?: boolean | number | string | string[];
  values?: string[];
  valueLabels?: string[];
  valueLabelsEn?: string[];
  actionId?: string;
  buttonStyle?: string;
  badge?: string;
  badgeTone?: string;
  visibleWhen?: string;
  browseKind?: "file" | "folder";
  items?: PluginSettingDescriptor[];
}

export interface PluginTargetSpec {
  runtime?: string;
  entry: string;
}

export interface PluginManifest {
  id: string;
  name: string;
  nameEn?: string;
  version: string;
  description: string;
  descriptionEn?: string;
  author?: string;
  apiVersion: 5;
  runtime: "js";
  entry: string;
  minAppVersion?: string;
  platforms?: PluginPlatform[];
  permissions?: PluginPermission[];
  capabilities?: string[];
  features?: string[];
  featuresEn?: string[];
  hotkeys?: PluginHotkeyDeclaration[];
  settings?: PluginSettingDescriptor[];
  targets?: Record<string, PluginTargetSpec>;
}

export const UNIFIED_PLUGIN_API_VERSION = 5;
