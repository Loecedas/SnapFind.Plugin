#include "rpc.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_next_id = 1;

char *rpc_read_line(void) {
    /* Static input chunk state is consumed strictly sequentially. Reentrant calls from
       host_bridge_call start only after the outer call has returned its complete line. */
    static unsigned char in_buf[16384];
    static size_t pos = 0;
    static size_t avail = 0;
    static int stream_end = 0;

    size_t cap = 4096;
    size_t len = 0;
    char *buf = (char *)malloc(cap);
    if (!buf) return NULL;

    for (;;) {
        while (pos < avail) {
            unsigned char ch = in_buf[pos++];
            if (ch == '\n') goto line_done;
            if (ch == '\r') continue;
            if (len + 1 >= cap) {
                size_t next_cap = cap * 2;
                char *next = (char *)realloc(buf, next_cap);
                if (!next) {
                    free(buf);
                    return NULL;
                }
                buf = next;
                cap = next_cap;
            }
            buf[len++] = (char)ch;
        }

        if (stream_end) break;
        pos = 0;
        avail = fread(in_buf, 1, sizeof(in_buf), stdin);
        if (avail == 0 || feof(stdin)) stream_end = 1;
    }

    if (len == 0) {
        free(buf);
        return NULL;
    }

line_done:
    buf[len] = '\0';
    return buf;
}

int rpc_write_line(const char *json_line) {
    if (!json_line) return -1;
    if (fputs(json_line, stdout) == EOF) return -1;
    if (fputc('\n', stdout) == EOF) return -1;
    return fflush(stdout) == 0 ? 0 : -1;
}

int rpc_write_result(const char *id_json, const char *result_json) {
    const char *id = id_json ? id_json : "null";
    const char *res = result_json ? result_json : "null";
    size_t needed = strlen(id) + strlen(res) + 64;
    char *out = (char *)malloc(needed);
    if (!out) return -1;
    snprintf(out, needed, "{\"jsonrpc\":\"2.0\",\"id\":%s,\"result\":%s}", id, res);
    int rc = rpc_write_line(out);
    free(out);
    return rc;
}

int rpc_write_error(const char *id_json, int code, const char *message) {
    const char *id = id_json ? id_json : "null";
    const char *msg = message ? message : "unknown error";
    size_t msg_len = strlen(msg);
    size_t esc_cap = msg_len * 2 + 1;
    char *esc = (char *)malloc(esc_cap);
    if (!esc) return -1;

    size_t j = 0;
    for (size_t i = 0; i < msg_len; i++) {
        unsigned char c = (unsigned char)msg[i];
        if (c == '"' || c == '\\') {
            esc[j++] = '\\';
            esc[j++] = (char)c;
        } else if (c == '\n') {
            esc[j++] = '\\';
            esc[j++] = 'n';
        } else if (c == '\r') {
            esc[j++] = '\\';
            esc[j++] = 'r';
        } else if (c < 0x20) {
            esc[j++] = ' ';
        } else {
            esc[j++] = (char)c;
        }
    }
    esc[j] = '\0';

    size_t needed = strlen(id) + j + 128;
    char *out = (char *)malloc(needed);
    if (!out) {
        free(esc);
        return -1;
    }
    snprintf(out, needed,
        "{\"jsonrpc\":\"2.0\",\"id\":%s,\"error\":{\"code\":%d,\"message\":\"%s\"}}",
        id, code, esc);
    int rc = rpc_write_line(out);
    free(out);
    free(esc);
    return rc;
}

int rpc_next_request_id(void) {
    return g_next_id++;
}
