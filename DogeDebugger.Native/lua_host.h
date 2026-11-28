#pragma once
#include <stdint.h>
#include <stddef.h>
#include "lua.h"
#include "lauxlib.h"
#include "lualib.h"

typedef int (__cdecl *dd_read)(void*, int, uint64_t, uint64_t*);
typedef int (__cdecl *dd_symbol)(void*, const char*, size_t, uint64_t*);
typedef int (__cdecl *dd_file_call)(void*, int, int64_t, int64_t, int64_t, const void*, int, void*, int, int64_t*, char*, int);
typedef int (__cdecl *dd_cancelled)(void*);
typedef void (__cdecl *dd_output)(void*, const char*, size_t, int);
typedef struct dd_lua {
    lua_State* state;
    size_t allocated;
    dd_read read;
    dd_symbol symbol;
    void* user;
    unsigned ticks;
    const char* expression;
    const char* description;
    const char* address_text;
    int64_t record_id;
    uint64_t base;
    int offset_count;
    int value_mode;
    const char* old_value;
    char* value_result;
    int value_capacity;
    dd_file_call file;
    dd_cancelled cancelled;
    unsigned limit;
    int aborted;
    const char* abort_reason;
    const char* script;
    char* output;
    int output_size, output_used;
    unsigned depth;
    dd_file_call records;
    dd_output emit;
    char output_storage[65536];
} dd_lua;
static inline dd_lua* dd_host(lua_State* state) { return *(dd_lua**)lua_getextraspace(state); }
void dd_initialize_files(lua_State* state);
void dd_initialize_records(lua_State* state);
void dd_initialize_custom_types(lua_State* state);
typedef struct dd_custom_request {
    int operation;
    int64_t id, revision;
    uint64_t address;
    const void* input;
    int input_size;
    void* output;
    int capacity, written;
} dd_custom_request;
int dd_custom_operation(lua_State* state);
int dd_push_expression_record(lua_State* state, int64_t document_id);
int dd_invoke_record_event(lua_State* state);
int dd_invoke_record_destroy(lua_State* state);
