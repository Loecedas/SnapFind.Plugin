#ifndef SNAPFIND_HOST_BRIDGE_H
#define SNAPFIND_HOST_BRIDGE_H

#include "quickjs.h"

/* 在 JS 全局对象上挂载受控的 __snapfindHost，不暴露文件/进程/原生网络。 */
int host_bridge_install(JSContext *ctx);

/* 向上层宿主发送 host.* 请求并等待匹配的 JSON-RPC 响应。 */
char *host_bridge_call(const char *method, const char *params_json, char **out_error_json);

#endif
