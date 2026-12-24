#include "runtime.h"
#include "host_bridge.h"
#include "rpc.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static char *read_file_all(const char *path, size_t *out_len) {
    FILE *fp = fopen(path, "rb");
    if (!fp) return NULL;
    fseek(fp, 0, SEEK_END);
    long sz = ftell(fp);
    fseek(fp, 0, SEEK_SET);
    if (sz < 0) {
        fclose(fp);
        return NULL;
    }
    char *buf = (char *)malloc((size_t)sz + 1);
    if (!buf) {
        fclose(fp);
        return NULL;
    }
    size_t read_n = fread(buf, 1, (size_t)sz, fp);
    fclose(fp);
    buf[read_n] = '\0';
    if (out_len) *out_len = read_n;
    return buf;
}

static char *strdup_safe(const char *s) {
    if (!s) return NULL;
    size_t n = strlen(s);
    char *copy = (char *)malloc(n + 1);
    if (!copy) return NULL;
    memcpy(copy, s, n + 1);
    return copy;
}

static void drain_jobs(JSRuntime *rt) {
    JSContext *job_ctx = NULL;
    while (JS_ExecutePendingJob(rt, &job_ctx) > 0) {
    }
}

int plugin_runtime_init(PluginRuntime *pr) {
    memset(pr, 0, sizeof(*pr));
    pr->rt = JS_NewRuntime();
    if (!pr->rt) return -1;

    /* 限制单个插件内存上限为 64 MB */
    JS_SetMemoryLimit(pr->rt, 64 * 1024 * 1024);

    pr->ctx = JS_NewContext(pr->rt);
    if (!pr->ctx) {
        JS_FreeRuntime(pr->rt);
        pr->rt = NULL;
        return -1;
    }

    if (host_bridge_install(pr->ctx) != 0) {
        plugin_runtime_free(pr);
        return -1;
    }

    pr->initialized = 1;
    return 0;
}

int plugin_runtime_load_script(PluginRuntime *pr, const char *script_path) {
    size_t len = 0;
    char *code = read_file_all(script_path, &len);
    if (!code) {
        fprintf(stderr, "[snapfind-plugin-host] failed to read script: %s\n", script_path);
        return -1;
    }

    JSValue val = JS_Eval(pr->ctx, code, len, script_path, JS_EVAL_TYPE_GLOBAL);
    free(code);
    if (JS_IsException(val)) {
        JSValue exc = JS_GetException(pr->ctx);
        const char *msg = JS_ToCString(pr->ctx, exc);
        fprintf(stderr, "[snapfind-plugin-host] load error: %s\n", msg ? msg : "unknown");
        if (msg) JS_FreeCString(pr->ctx, msg);
        JS_FreeValue(pr->ctx, exc);
        return -1;
    }

    JS_FreeValue(pr->ctx, val);
    drain_jobs(pr->rt);
    return 0;
}

char *plugin_runtime_call_rpc(PluginRuntime *pr, const char *method, const char *params_json, int *out_err_code) {
    if (out_err_code) *out_err_code = 0;

    JSValue global = JS_GetGlobalObject(pr->ctx);
    JSValue handler = JS_GetPropertyStr(pr->ctx, global, "handleRpc");
    if (!JS_IsFunction(pr->ctx, handler)) {
        JS_FreeValue(pr->ctx, handler);
        JS_FreeValue(pr->ctx, global);
        if (out_err_code) *out_err_code = RPC_ERR_METHOD_NOT_FOUND;
        return strdup_safe("plugin does not export handleRpc");
    }

    JSValue args[2];
    args[0] = JS_NewString(pr->ctx, method);
    const char *p = params_json ? params_json : "{}";
    args[1] = JS_ParseJSON(pr->ctx, p, strlen(p), "<rpc-params>");
    if (JS_IsException(args[1])) {
        JS_FreeValue(pr->ctx, args[0]);
        JS_FreeValue(pr->ctx, handler);
        JS_FreeValue(pr->ctx, global);
        if (out_err_code) *out_err_code = RPC_ERR_INVALID_PARAMS;
        return strdup_safe("invalid rpc params json");
    }

    JSValue ret = JS_Call(pr->ctx, handler, global, 2, args);
    JS_FreeValue(pr->ctx, args[0]);
    JS_FreeValue(pr->ctx, args[1]);
    JS_FreeValue(pr->ctx, handler);
    JS_FreeValue(pr->ctx, global);

    drain_jobs(pr->rt);

    if (JS_IsException(ret)) {
        JSValue exc = JS_GetException(pr->ctx);
        const char *msg = JS_ToCString(pr->ctx, exc);
        char *copy = strdup_safe(msg ? msg : "plugin exception");
        if (msg) JS_FreeCString(pr->ctx, msg);
        JS_FreeValue(pr->ctx, exc);
        if (out_err_code) *out_err_code = RPC_ERR_PLUGIN_ERROR;
        return copy;
    }

    /* 解包已 resolve 的 Promise */
    int state = JS_PromiseState(pr->ctx, ret);
    if (state == JS_PROMISE_FULFILLED) {
        JSValue resolved = JS_PromiseResult(pr->ctx, ret);
        JS_FreeValue(pr->ctx, ret);
        ret = resolved;
    } else if (state == JS_PROMISE_REJECTED) {
        JSValue reason = JS_PromiseResult(pr->ctx, ret);
        JS_FreeValue(pr->ctx, ret);
        const char *msg = JS_ToCString(pr->ctx, reason);
        char *copy = strdup_safe(msg ? msg : "promise rejected");
        if (msg) JS_FreeCString(pr->ctx, msg);
        JS_FreeValue(pr->ctx, reason);
        if (out_err_code) *out_err_code = RPC_ERR_PLUGIN_ERROR;
        return copy;
    }

    JSValue json = JS_JSONStringify(pr->ctx, ret, JS_UNDEFINED, JS_UNDEFINED);
    JS_FreeValue(pr->ctx, ret);
    if (JS_IsException(json) || JS_IsUndefined(json)) {
        JS_FreeValue(pr->ctx, json);
        return strdup_safe("null");
    }

    const char *s = JS_ToCString(pr->ctx, json);
    char *copy = strdup_safe(s ? s : "null");
    if (s) JS_FreeCString(pr->ctx, s);
    JS_FreeValue(pr->ctx, json);
    return copy;
}

void plugin_runtime_free(PluginRuntime *pr) {
    if (pr->ctx) {
        JS_FreeContext(pr->ctx);
        pr->ctx = NULL;
    }
    if (pr->rt) {
        JS_FreeRuntime(pr->rt);
        pr->rt = NULL;
    }
    pr->initialized = 0;
}
