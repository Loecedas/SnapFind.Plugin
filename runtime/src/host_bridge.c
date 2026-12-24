#include "host_bridge.h"
#include "rpc.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static const char *skip_ws(const char *p) {
    while (*p && isspace((unsigned char)*p)) p++;
    return p;
}

/* Returns pointer one past the closing quote, or NULL on malformed JSON. */
static const char *skip_json_string(const char *p) {
    if (*p != '"') return NULL;
    for (p++; *p; p++) {
        if (*p == '\\' && p[1]) {
            p++;
        } else if (*p == '"') {
            return p + 1;
        }
    }
    return NULL;
}

/* Exact top-level string field match: avoids strstr matching params or substrings. */
static int json_has_string_field(const char *json, const char *key, const char *value) {
    const char *p = skip_ws(json);
    if (*p != '{') return 0;
    p++;
    int depth = 1;
    size_t key_len = strlen(key);
    size_t val_len = strlen(value);

    while (*p && depth > 0) {
        if (*p == '"') {
            const char *end = skip_json_string(p);
            if (!end) return 0;
            if (depth == 1) {
                const char *colon = skip_ws(end);
                if (*colon == ':' && (size_t)(end - p - 2) == key_len &&
                    memcmp(p + 1, key, key_len) == 0) {
                    const char *vp = skip_ws(colon + 1);
                    if (*vp == '"') {
                        const char *vend = skip_json_string(vp);
                        if (vend && (size_t)(vend - vp - 2) == val_len &&
                            memcmp(vp + 1, value, val_len) == 0) {
                            return 1;
                        }
                    }
                }
            }
            p = end;
            continue;
        }
        if (*p == '{' || *p == '[') depth++;
        else if (*p == '}' || *p == ']') depth--;
        p++;
    }
    return 0;
}

char *host_bridge_call(const char *method, const char *params_json, char **out_error_json) {
    if (out_error_json) *out_error_json = NULL;
    int req_id = rpc_next_request_id();
    char id_buf[32];
    char expected_id[32];
    snprintf(id_buf, sizeof(id_buf), "\"h-%d\"", req_id);
    snprintf(expected_id, sizeof(expected_id), "h-%d", req_id);

    const char *params = params_json ? params_json : "{}";
    size_t needed = strlen(id_buf) + strlen(method) + strlen(params) + 80;
    char *req = (char *)malloc(needed);
    if (!req) return NULL;
    snprintf(req, needed,
        "{\"jsonrpc\":\"2.0\",\"id\":%s,\"method\":\"%s\",\"params\":%s}",
        id_buf, method, params);

    if (rpc_write_line(req) != 0) {
        free(req);
        return NULL;
    }
    free(req);

    /* 读取直到匹配到当前宿主请求 ID 的响应。 */
    for (;;) {
        char *line = rpc_read_line();
        if (!line) return NULL;
        if (json_has_string_field(line, "id", expected_id)) {
            if (strstr(line, "\"error\"") != NULL && out_error_json) {
                *out_error_json = line;
                return NULL;
            }
            return line;
        }
        fprintf(stderr, "[snapfind-plugin-host] ignored unexpected message during host call\n");
        free(line);
    }
}

static JSValue js_host_raw_call(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv) {
    (void)this_val;
    if (argc < 1) return JS_ThrowTypeError(ctx, "host call requires method name");
    const char *method = JS_ToCString(ctx, argv[0]);
    if (!method) return JS_EXCEPTION;

    const char *params_json = "{}";
    JSValue json_val = JS_UNDEFINED;
    if (argc >= 2 && !JS_IsUndefined(argv[1])) {
        json_val = JS_JSONStringify(ctx, argv[1], JS_UNDEFINED, JS_UNDEFINED);
        if (!JS_IsException(json_val)) {
            const char *s = JS_ToCString(ctx, json_val);
            if (s) params_json = s;
        }
    }

    char *err_line = NULL;
    char *resp_line = host_bridge_call(method, params_json, &err_line);

    if (params_json && argc >= 2 && !JS_IsUndefined(argv[1]) && !JS_IsException(json_val)) {
        JS_FreeCString(ctx, params_json);
    }
    JS_FreeCString(ctx, method);
    if (!JS_IsUndefined(json_val)) JS_FreeValue(ctx, json_val);

    if (err_line) {
        JSValue parsed = JS_ParseJSON(ctx, err_line, strlen(err_line), "<host-error>");
        free(err_line);
        JSValue err_obj = JS_GetPropertyStr(ctx, parsed, "error");
        JS_FreeValue(ctx, parsed);
        JSValue msg_val = JS_GetPropertyStr(ctx, err_obj, "message");
        const char *msg = JS_ToCString(ctx, msg_val);
        JSValue thrown = JS_ThrowInternalError(ctx, "%s", msg ? msg : "host call failed");
        if (msg) JS_FreeCString(ctx, msg);
        JS_FreeValue(ctx, msg_val);
        JS_FreeValue(ctx, err_obj);
        return thrown;
    }

    if (!resp_line) {
        return JS_ThrowInternalError(ctx, "host closed connection");
    }

    JSValue parsed = JS_ParseJSON(ctx, resp_line, strlen(resp_line), "<host-response>");
    free(resp_line);
    if (JS_IsException(parsed)) return parsed;
    JSValue result = JS_GetPropertyStr(ctx, parsed, "result");
    JS_FreeValue(ctx, parsed);
    return result;
}

static JSValue js_host_log(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv) {
    (void)this_val;
    if (argc < 1) return JS_UNDEFINED;
    const char *msg = JS_ToCString(ctx, argv[0]);
    const char *level = argc >= 2 ? JS_ToCString(ctx, argv[1]) : NULL;
    if (msg) {
        fprintf(stderr, "[plugin:%s] %s\n", level ? level : "info", msg);
        fflush(stderr);
        JS_FreeCString(ctx, msg);
    }
    if (level) JS_FreeCString(ctx, level);
    return JS_UNDEFINED;
}

int host_bridge_install(JSContext *ctx) {
    JSValue global = JS_GetGlobalObject(ctx);
    JSValue host = JS_NewObject(ctx);
    JS_SetPropertyStr(ctx, host, "__call", JS_NewCFunction(ctx, js_host_raw_call, "__call", 2));
    JS_SetPropertyStr(ctx, host, "log", JS_NewCFunction(ctx, js_host_log, "log", 2));
    JS_SetPropertyStr(ctx, global, "__snapfindHost", host);
    JS_FreeValue(ctx, global);

    const char *bootstrap =
        "(function(){"
        "  const h = globalThis.__snapfindHost;"
        "  const wrap = (method) => (params) => Promise.resolve().then(() => h.__call(method, params ?? {}));"
        "  h.getSettings = () => wrap('host.getSettings')({});"
        "  h.saveSetting = (key, value) => wrap('host.saveSetting')({ key, value });"
        "  h.getClipboardText = () => wrap('host.getClipboardText')({});"
        "  h.setClipboardText = (text) => wrap('host.setClipboardText')({ text });"
        "  h.setClipboardTable = (tsv, html) => wrap('host.setClipboardTable')({ tsv, html });"
        "  h.capture = () => wrap('host.capture')({});"
        "  h.captureTable = () => wrap('host.captureTable')({});"
        "  h.recognize = (pngBase64) => wrap('host.recognize')({ pngBase64 });"
        "  h.recognizeBlocks = (pngBase64) => wrap('host.recognizeBlocks')({ pngBase64 });"
        "  h.decodeBarcode = (req) => { const r = (req && typeof req === 'object') ? req : { pngBase64: String(req ?? ''), imageBase64: String(req ?? '') }; return wrap('host.decodeBarcode')(r); };"
        "  h.pasteToActiveApp = (text) => wrap('host.pasteToActiveApp')({ text: String(text ?? '') });"
        "  h.getStagedTexts = () => wrap('host.getStagedTexts')({});"
        "  h.showResult = (text) => wrap('host.showResult')({ text });"
        "  h.showNotification = (title, message) => wrap('host.showNotification')({ title, message });"
        "  h.openSearch = (query) => wrap('host.openSearch')({ query });"
        "  h.openExternal = (url) => wrap('host.openExternal')({ url });"
        "  h.httpFetch = (request) => wrap('host.httpFetch')(request);"
        "  h.storageGet = (key) => wrap('host.storageGet')({ key });"
        "  h.storageSet = (key, value) => wrap('host.storageSet')({ key, value });"
        "  h.storageDelete = (key) => wrap('host.storageDelete')({ key });"
        "})();";

    JSValue res = JS_Eval(ctx, bootstrap, strlen(bootstrap), "<host-bootstrap>", JS_EVAL_TYPE_GLOBAL);
    int ok = !JS_IsException(res);
    JS_FreeValue(ctx, res);
    return ok ? 0 : -1;
}
