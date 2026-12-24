const globalScope = globalThis;

function localize(locale, zh, en) {
  return locale && String(locale).toLowerCase().startsWith("en") ? en : zh;
}

const plugin = {
  async init(params) {
    return {
      ok: true,
      capabilities: ["textTransform", "command", "settingsAction"],
      pluginId: params.pluginId
    };
  },

  async onText(params) {
    const enabled = params.settings?.enabled !== false;
    const text = (params.text ?? "").trim();
    if (!enabled || !text) {
      return {};
    }

    return {
      ui: {
        type: "inline_card",
        title: localize(params.locale, "示例插件", "Starter Plugin"),
        body: localize(
          params.locale,
          `已识别 ${text.length} 个字符`,
          `Recognized ${text.length} characters`
        ),
        copyable: true
      }
    };
  },

  async invokeCommand(params) {
    return {
      ui: {
        type: "toast",
        title: localize(params.locale, "示例插件", "Starter Plugin"),
        body: localize(
          params.locale,
          `命令已执行：${params.commandId}`,
          `Command executed: ${params.commandId}`
        )
      }
    };
  },

  async settingsAction(params) {
    return {
      ui: {
        type: "toast",
        title: localize(params.locale, "设置动作", "Settings Action"),
        body: localize(params.locale, `已完成：${params.actionId}`, `Done: ${params.actionId}`)
      }
    };
  }
};

globalScope.__snapfindPlugin = plugin;
globalScope.handleRpc = async (method, params = {}) => {
  switch (method) {
    case "plugin.init":
      return plugin.init(params);
    case "plugin.activate":
    case "plugin.deactivate":
    case "plugin.dispose":
    case "event.notify":
      return { ok: true };
    case "result.onText":
      return plugin.onText(params);
    case "command.invoke":
      return plugin.invokeCommand(params);
    case "settings.action":
      return plugin.settingsAction(params);
    default:
      return {};
  }
};

export default plugin;
