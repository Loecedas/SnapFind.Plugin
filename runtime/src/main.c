#include "rpc.h"
#include "runtime.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static char *extract_json_field_raw(const char *json, const char *key) {
    char pattern[64];
    snprintf(pattern, sizeof(pattern), "\"%s\"", key);
    const char *pos = strstr(json, pattern);
    if (!pos) return NULL;
    pos = strchr(pos + strlen(pattern), ':');
    if (!pos) return NULL;
    pos++;
    while (*pos == ' ' || *pos == '\t') pos++;

    const char *start = pos;
    if (*pos == '"') {
        pos++;
        while (*pos && !(*pos == '"' && *(pos - 1) != '\\')) pos++;
        if (*pos == '"') pos++;
    } else if (*pos == '{' || *pos == '[') {
        char open = *pos;
        char close = open == '{' ? '}' : ']';
        int depth = 0;
        int in_str = 0;
        while (*pos) {
            if (*pos == '"' && *(pos - 1) != '\\') in_str = !in_str;
            if (!in_str) {
                if (*pos == open) depth++;
                else if (*pos == close) {
                    depth--;
                    if (depth == 0) {
                        pos++;
                        break;
                    }
                }
            }
            pos++;
        }
    } else {
        while (*pos && *pos != ',' && *pos != '}' && *pos != ' ') pos++;
    }

    size_t len = (size_t)(pos - start);
    char *out = (char *)malloc(len + 1);
    if (!out) return NULL;
    memcpy(out, start, len);
    out[len] = '\0';
    return out;
}

static char *unquote_string(const char *raw) {
    if (!raw || raw[0] != '"') return NULL;
    size_t len = strlen(raw);
    if (len < 2) return NULL;
    char *out = (char *)malloc(len);
    if (!out) return NULL;
    size_t j = 0;
    for (size_t i = 1; i + 1 < len; i++) {
        if (raw[i] == '\\' && i + 2 < len) {
            i++;
        }
        out[j++] = raw[i];
    }
    out[j] = '\0';
    return out;
}

int main(int argc, char **argv) {
    if (argc >= 2 && strcmp(argv[1], "--version") == 0) {
        printf("%s\n", SNAPFIND_PLUGIN_HOST_VERSION);
        return 0;
    }

    const char *script_path = NULL;
    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--entry") == 0 && i + 1 < argc) {
            script_path = argv[++i];
        }
    }

    PluginRuntime pr;
    if (plugin_runtime_init(&pr) != 0) {
        fprintf(stderr, "[snapfind-plugin-host] runtime init failed\n");
        return 1;
    }

    if (script_path && plugin_runtime_load_script(&pr, script_path) != 0) {
        plugin_runtime_free(&pr);
        return 2;
    }

    for (;;) {
        char *line = rpc_read_line();
        if (!line) break;
        if (line[0] == '\0') {
            free(line);
            continue;
        }

        char *id_raw = extract_json_field_raw(line, "id");
        char *method_raw = extract_json_field_raw(line, "method");
        char *method = unquote_string(method_raw);
        char *params_raw = extract_json_field_raw(line, "params");

        if (!method) {
            rpc_write_error(id_raw, RPC_ERR_INVALID_REQUEST, "missing method");
        } else {
            int err_code = 0;
            char *res = plugin_runtime_call_rpc(&pr, method, params_raw ? params_raw : "{}", &err_code);
            if (err_code != 0) {
                rpc_write_error(id_raw, err_code, res ? res : "plugin error");
            } else {
                rpc_write_result(id_raw, res ? res : "null");
            }
            free(res);
            if (strcmp(method, "plugin.dispose") == 0) {
                free(id_raw);
                free(method_raw);
                free(method);
                free(params_raw);
                free(line);
                break;
            }
        }

        free(id_raw);
        free(method_raw);
        free(method);
        free(params_raw);
        free(line);
    }

    plugin_runtime_free(&pr);
    return 0;
}
