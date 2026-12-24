import type { HostApi } from "./host.ts";
import type { PluginUiDirective } from "./ui.ts";

export interface PluginInitParams {
  hostVersion: string;
  platform: "windows" | "macos";
  locale: string;
  pluginId: string;
  pluginDir: string;
  settings: Record<string, unknown>;
}

export interface ResultOnTextParams {
  text: string;
  mode?: "single" | "multi";
  locale: string;
  settings: Record<string, unknown>;
}

export interface ResultOnTextResult {
  text?: string;
  handled?: boolean;
  ui?: PluginUiDirective | PluginUiDirective[];
}

export interface CommandInvokeParams {
  commandId: string;
  clipboardText?: string;
  selectedText?: string;
  locale: string;
  settings: Record<string, unknown>;
}

export interface CommandInvokeResult {
  message?: string;
  ui?: PluginUiDirective | PluginUiDirective[];
}

export interface ResultActionDescriptor {
  id: string;
  label: string;
  labelEn?: string;
  style?: "primary" | "secondary" | "danger";
}

export interface ResultActionParams {
  actionId: string;
  text: string;
  locale: string;
  settings: Record<string, unknown>;
}

export interface ResultActionOutcome {
  text?: string;
  copyText?: string;
  ui?: PluginUiDirective | PluginUiDirective[];
}

export interface OcrPreProcessParams {
  pngBase64: string;
  locale: string;
  settings: Record<string, unknown>;
}

export interface OcrPreProcessResult {
  handled: boolean;
  text?: string;
  prefixText?: string;
  ui?: PluginUiDirective | PluginUiDirective[];
}

export interface SearchQueryParams {
  query: string;
  locale: string;
  settings: Record<string, unknown>;
}

export interface SearchResultItem {
  id: string;
  title: string;
  subtitle?: string;
  text?: string;
  badge?: string;
}

export interface ExportRunParams {
  items: string[];
  format?: string;
  locale: string;
  settings: Record<string, unknown>;
}

export interface ExportRunResult {
  ok: boolean;
  outputPath?: string;
  error?: string;
  ui?: PluginUiDirective | PluginUiDirective[];
}

export interface SettingsActionParams {
  actionId: string;
  settings: Record<string, unknown>;
  locale: string;
}

export interface SettingsActionResult {
  ui?: PluginUiDirective | PluginUiDirective[];
  settingsPatch?: Record<string, unknown>;
}

export interface HotkeyInvokeParams {
  hotkeyId: string;
  locale: string;
  settings: Record<string, unknown>;
}

export interface EventNotifyParams {
  event: string;
  payload?: Record<string, unknown>;
  locale: string;
  settings: Record<string, unknown>;
}

export interface PluginDefinition {
  init?(params: PluginInitParams, host: HostApi): Promise<{ ok: boolean; capabilities?: string[] }> | { ok: boolean; capabilities?: string[] };
  activate?(host: HostApi): Promise<void> | void;
  deactivate?(host: HostApi): Promise<void> | void;
  dispose?(): Promise<void> | void;
  onText?(params: ResultOnTextParams, host: HostApi): Promise<ResultOnTextResult> | ResultOnTextResult;
  invokeCommand?(params: CommandInvokeParams, host: HostApi): Promise<CommandInvokeResult> | CommandInvokeResult;
  getResultActions?(params: ResultOnTextParams, host: HostApi): Promise<ResultActionDescriptor[]> | ResultActionDescriptor[];
  invokeResultAction?(params: ResultActionParams, host: HostApi): Promise<ResultActionOutcome> | ResultActionOutcome;
  preProcessOcr?(params: OcrPreProcessParams, host: HostApi): Promise<OcrPreProcessResult> | OcrPreProcessResult;
  search?(params: SearchQueryParams, host: HostApi): Promise<SearchResultItem[]> | SearchResultItem[];
  exportItems?(params: ExportRunParams, host: HostApi): Promise<ExportRunResult> | ExportRunResult;
  settingsAction?(params: SettingsActionParams, host: HostApi): Promise<SettingsActionResult> | SettingsActionResult;
  invokeHotkey?(params: HotkeyInvokeParams, host: HostApi): Promise<{ ui?: PluginUiDirective | PluginUiDirective[] }> | { ui?: PluginUiDirective | PluginUiDirective[] };
  onEvent?(params: EventNotifyParams, host: HostApi): Promise<void> | void;
}
