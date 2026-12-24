#ifndef SNAPFIND_RUNTIME_H
#define SNAPFIND_RUNTIME_H

#include "quickjs.h"

#define SNAPFIND_PLUGIN_HOST_VERSION "1.0.0"

typedef struct PluginRuntime {
    JSRuntime *rt;
    JSContext *ctx;
    int initialized;
} PluginRuntime;

int plugin_runtime_init(PluginRuntime *pr);
int plugin_runtime_load_script(PluginRuntime *pr, const char *script_path);
char *plugin_runtime_call_rpc(PluginRuntime *pr, const char *method, const char *params_json, int *out_err_code);
void plugin_runtime_free(PluginRuntime *pr);

#endif
