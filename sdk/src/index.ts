export * from "./manifest.ts";
export * from "./ui.ts";
export * from "./host.ts";
export * from "./capabilities.ts";

import type { PluginDefinition } from "./capabilities.ts";
import type { HostApi } from "./host.ts";

export function localize(locale: string | undefined, zh: string, en: string): string {
  return locale && locale.toLowerCase().startsWith("en") ? en : zh;
}

export function definePlugin(definition: PluginDefinition): PluginDefinition {
  const globalTarget = globalThis as Record<string, unknown>;
  const rpcHost = globalTarget.__snapfindHost as HostApi | undefined;

  globalTarget.__snapfindPlugin = definition;
  globalTarget.handleRpc = async (method: string, params: Record<string, unknown> = {}) => {
    const host = (globalTarget.__snapfindHost as HostApi | undefined) ?? rpcHost;
    if (!host) {
      throw new Error("SnapFind host bridge is not initialized.");
    }

    switch (method) {
      case "plugin.init":
        if (definition.init) {
          return await definition.init(params as never, host);
        }
        return { ok: true };
      case "plugin.activate":
        if (definition.activate) await definition.activate(host);
        return { ok: true };
      case "plugin.deactivate":
        if (definition.deactivate) await definition.deactivate(host);
        return { ok: true };
      case "plugin.dispose":
        if (definition.dispose) await definition.dispose();
        return { ok: true };
      case "result.onText":
        return definition.onText ? await definition.onText(params as never, host) : {};
      case "command.invoke":
        return definition.invokeCommand ? await definition.invokeCommand(params as never, host) : {};
      case "result.actions":
        return {
          actions: definition.getResultActions ? await definition.getResultActions(params as never, host) : []
        };
      case "result.action":
        return definition.invokeResultAction ? await definition.invokeResultAction(params as never, host) : {};
      case "ocr.preprocess":
        return definition.preProcessOcr ? await definition.preProcessOcr(params as never, host) : { handled: false };
      case "search.query":
        return {
          items: definition.search ? await definition.search(params as never, host) : []
        };
      case "export.run":
        return definition.exportItems ? await definition.exportItems(params as never, host) : { ok: false, error: "Not implemented" };
      case "settings.action":
        return definition.settingsAction ? await definition.settingsAction(params as never, host) : {};
      case "hotkey.invoke":
        return definition.invokeHotkey ? await definition.invokeHotkey(params as never, host) : {};
      case "event.notify":
        if (definition.onEvent) await definition.onEvent(params as never, host);
        return { ok: true };
      default:
        throw new Error(`Unknown plugin method: ${method}`);
    }
  };

  return definition;
}

export const RpcErrorCodes = {
  PARSE_ERROR: -32700,
  INVALID_REQUEST: -32600,
  METHOD_NOT_FOUND: -32601,
  INVALID_PARAMS: -32602,
  INTERNAL_ERROR: -32603,
  PERMISSION_DENIED: -32001,
  TIMEOUT: -32002,
  PLUGIN_ERROR: -32003,
  UNSUPPORTED_API: -32004,
} as const;
