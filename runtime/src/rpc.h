#ifndef SNAPFIND_RPC_H
#define SNAPFIND_RPC_H

#include <stddef.h>

#define RPC_ERR_PARSE_ERROR      -32700
#define RPC_ERR_INVALID_REQUEST  -32600
#define RPC_ERR_METHOD_NOT_FOUND -32601
#define RPC_ERR_INVALID_PARAMS   -32602
#define RPC_ERR_INTERNAL_ERROR   -32603
#define RPC_ERR_PERMISSION_DENIED -32001
#define RPC_ERR_TIMEOUT          -32002
#define RPC_ERR_PLUGIN_ERROR     -32003
#define RPC_ERR_UNSUPPORTED_API  -32004

/* 从 stdin 读取一行 JSON-RPC 消息，调用者负责 free 返回值。返回 NULL 表示 EOF。 */
char *rpc_read_line(void);

/* 向 stdout 写入一行 JSON-RPC 消息并立即 flush。 */
int rpc_write_line(const char *json_line);

/* 写入成功响应。id_json 需是合法 JSON 标量（如 "1" 或 "\"abc\""）。 */
int rpc_write_result(const char *id_json, const char *result_json);

/* 写入错误响应。 */
int rpc_write_error(const char *id_json, int code, const char *message);

/* 生成新的单调递增宿主请求 ID（如 "host-1"）。 */
int rpc_next_request_id(void);

#endif
