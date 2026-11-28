#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include "lua_host.h"

static void* dd_allocator(void* user, void* pointer, size_t old_size, size_t new_size) {
    dd_lua* host = (dd_lua*)user;
    if (pointer == NULL) old_size = 0;
    if (new_size == 0) { free(pointer); host->allocated -= old_size; return NULL; }
    if (new_size > 16 * 1024 * 1024 || host->allocated - old_size > 16 * 1024 * 1024 - new_size) return NULL;
    void* replacement = realloc(pointer, new_size);
    if (replacement) host->allocated = host->allocated - old_size + new_size;
    return replacement;
}

static void dd_budget(lua_State* state, lua_Debug* debug) {
    (void)debug;
    dd_lua* host = dd_host(state);
    if (host->cancelled && host->cancelled(host->user)) { host->aborted = 1; host->abort_reason = "Table Lua cancelled."; }
    if (++host->ticks >= host->limit) { host->aborted = 1; host->abort_reason = "Lua instruction budget exceeded."; }
    if (host->aborted) luaL_error(state, "%s", host->abort_reason);
}
static uint64_t dd_address(lua_State* state, int index) {
    if (lua_type(state, index) == LUA_TSTRING) {
        size_t size;
        const char* text = lua_tolstring(state, index, &size);
        uint64_t address;
        dd_lua* host = dd_host(state);
        if (!host->symbol(host->user, text, size, &address)) luaL_error(state, "Unresolved address: %s", text);
        return address;
    }
    return (uint64_t)luaL_checkinteger(state, index);
}
static int dd_read_value(lua_State* state) {
    int kind = (int)lua_tointeger(state, lua_upvalueindex(1));
    uint64_t value;
    dd_lua* host = dd_host(state);
    if (!host->read(host->user, kind, dd_address(state, 1), &value)) { lua_pushnil(state); return 1; }
    if (kind == 5) { uint32_t bits = (uint32_t)value; float number; memcpy(&number, &bits, sizeof(number)); lua_pushnumber(state, number); return 1; }
    if (kind == 9) { double number; memcpy(&number, &value, sizeof(number)); lua_pushnumber(state, number); return 1; }
    if (kind == 2 && lua_toboolean(state, 2)) value = (uint64_t)(int64_t)(int16_t)value;
    if (kind == 4 && lua_toboolean(state, 2)) value = (uint64_t)(int64_t)(int32_t)value;
    if (kind == 8 && lua_toboolean(state, 2)) value = (uint64_t)(int64_t)value;
    lua_pushinteger(state, (lua_Integer)value);
    return 1;
}
static int dd_get_address(lua_State* state) {
    lua_pushinteger(state, (lua_Integer)dd_address(state, 1));
    return 1;
}
static void dd_register_read(lua_State* state, const char* name, int kind) {
    lua_pushinteger(state, kind);
    lua_pushcclosure(state, dd_read_value, 1);
    lua_setglobal(state, name);
}
static int dd_protected_call(lua_State* L) {
    int arguments = lua_gettop(L) - 1;
    luaL_checktype(L, 1, LUA_TFUNCTION);
    int status = lua_pcall(L, arguments, LUA_MULTRET, 0);
    if (dd_host(L)->aborted) return luaL_error(L, "%s", dd_host(L)->abort_reason);
    lua_pushboolean(L, status == LUA_OK); lua_insert(L, 1);
    return lua_gettop(L);
}
static int dd_print(lua_State* L) {
    dd_lua* host = dd_host(L);
    if (!host->output) return luaL_error(L, "print is only available during table script execution.");
    int arguments = lua_gettop(L);
    for (int i = 1; i <= arguments; ++i) {
        size_t size; const char* value = luaL_tolstring(L, i, &size);
        if (size + 2 >= (size_t)(host->output_size - host->output_used)) return luaL_error(L, "Table script output exceeds 64 KiB.");
        if (i > 1) host->output[host->output_used++] = '\t';
        memcpy(host->output + host->output_used, value, size); host->output_used += (int)size; lua_pop(L, 1);
    }
    if (host->output_used + 1 >= host->output_size) return luaL_error(L, "Table script output exceeds 64 KiB.");
    host->output[host->output_used++] = '\n'; host->output[host->output_used] = 0;
    return 0;
}
static int dd_extended_protected_call(lua_State* L) {
    int arguments = lua_gettop(L) - 2;
    luaL_checktype(L, 1, LUA_TFUNCTION); luaL_checktype(L, 2, LUA_TFUNCTION);
    lua_pushvalue(L, 2); lua_remove(L, 2); lua_insert(L, 1);
    int status = lua_pcall(L, arguments, LUA_MULTRET, 1);
    if (dd_host(L)->aborted) return luaL_error(L, "%s", dd_host(L)->abort_reason);
    lua_remove(L, 1); lua_pushboolean(L, status == LUA_OK); lua_insert(L, 1);
    return lua_gettop(L);
}
static int dd_initialize(lua_State* state) {
    luaL_requiref(state, LUA_GNAME, luaopen_base, 1); lua_pop(state, 1);
    luaL_requiref(state, LUA_MATHLIBNAME, luaopen_math, 1); lua_pop(state, 1);
    luaL_requiref(state, LUA_STRLIBNAME, luaopen_string, 1); lua_pop(state, 1);
    luaL_requiref(state, LUA_TABLIBNAME, luaopen_table, 1); lua_pop(state, 1);
    luaL_requiref(state, LUA_UTF8LIBNAME, luaopen_utf8, 1); lua_pop(state, 1);
    /* Protected-call wrappers propagate budget/cancellation aborts beyond
       script error handlers. Host I/O is exposed through explicit APIs. */
    const char* removed[] = { "pcall", "xpcall", "load", "loadfile", "dofile", "collectgarbage", "print", NULL };
    for (int i = 0; removed[i]; ++i) { lua_pushnil(state); lua_setglobal(state, removed[i]); }
    dd_register_read(state, "readInteger", 4);
    dd_register_read(state, "readSmallInteger", 2);
    dd_register_read(state, "readByte", 1);
    dd_register_read(state, "readQword", 8);
    dd_register_read(state, "readPointer", 0);
    dd_register_read(state, "readFloat", 5);
    dd_register_read(state, "readDouble", 9);
    lua_pushcfunction(state, dd_get_address); lua_setglobal(state, "getAddress");
    lua_newtable(state); lua_setfield(state, LUA_REGISTRYINDEX, "dd.compiled");
    lua_newtable(state); lua_setfield(state, LUA_REGISTRYINDEX, "dd.values");
    dd_initialize_files(state);
    dd_initialize_records(state);
    dd_initialize_custom_types(state);
    lua_pushcfunction(state, dd_protected_call); lua_setglobal(state, "pcall");
    lua_pushcfunction(state, dd_extended_protected_call); lua_setglobal(state, "xpcall");
    lua_pushcfunction(state, dd_print); lua_setglobal(state, "print");
    return 0;
}

__declspec(dllexport) dd_lua* __cdecl dd_lua_create(dd_read read, dd_symbol symbol, void* user) {
    dd_lua* host = (dd_lua*)calloc(1, sizeof(dd_lua));
    if (!host) return NULL;
    host->read = read; host->symbol = symbol; host->user = user;
    host->state = lua_newstate(dd_allocator, host);
    if (!host->state) { free(host); return NULL; }
    *(dd_lua**)lua_getextraspace(host->state) = host;
    lua_pushcfunction(host->state, dd_initialize);
    if (lua_pcall(host->state, 0, 0, 0) != LUA_OK) { lua_close(host->state); free(host); return NULL; }
    return host;
}
__declspec(dllexport) void __cdecl dd_lua_destroy(dd_lua* host) {
    if (host) {
        host->ticks = 0;
        host->limit = 20; host->aborted = 0; host->cancelled = NULL;
        host->output = host->output_storage; host->output_size = sizeof(host->output_storage); host->output_used = 0;
        lua_sethook(host->state, dd_budget, LUA_MASKCOUNT, 1000);
        lua_close(host->state);
        if (host->emit && host->output_used) host->emit(host->user, host->output_storage, host->output_used, 0);
        free(host);
    }
}

static int dd_evaluate(lua_State* state) {
    dd_lua* host = dd_host(state);
    lua_getfield(state, LUA_REGISTRYINDEX, host->value_mode ? "dd.values" : "dd.compiled");
    lua_getfield(state, -1, host->expression);
    if (lua_isnil(state, -1)) {
        lua_pop(state, 1);
        lua_pushfstring(state, host->value_mode ? "local memrec,address,oldvalue=...; local value=oldvalue; return %s"
            : "local memrec,address=...; return %s", host->expression);
        size_t length;
        const char* source = lua_tolstring(state, -1, &length);
        if (luaL_loadbufferx(state, source, length, "offset", "t") != LUA_OK) return lua_error(state);
        lua_remove(state, -2);
        lua_pushvalue(state, -1);
        lua_setfield(state, -3, host->expression);
    }
    lua_remove(state, -2);
    if (!dd_push_expression_record(state, host->record_id)) {
        lua_newtable(state);
        lua_pushinteger(state, (lua_Integer)host->record_id); lua_setfield(state, -2, "ID");
        lua_pushstring(state, host->description); lua_setfield(state, -2, "Description");
        lua_pushstring(state, host->address_text); lua_setfield(state, -2, "Address");
        lua_pushinteger(state, host->offset_count); lua_setfield(state, -2, "OffsetCount");
    }
    lua_pushinteger(state, (lua_Integer)host->base);
    if (host->value_mode) {
        size_t consumed = lua_stringtonumber(state, host->old_value);
        if (consumed == 0 || consumed != strlen(host->old_value) + 1)
            return luaL_error(state, "Current record value is not a valid Lua number.");
    }
    lua_call(state, host->value_mode ? 3 : 2, 1);
    if (host->value_mode) {
        int type = lua_type(state, -1);
        if (type != LUA_TNUMBER && type != LUA_TSTRING)
            return luaL_error(state, "Value expression must return a number or a numeric string.");
        size_t size;
        const char* text = lua_tolstring(state, -1, &size);
        if (size >= (size_t)host->value_capacity || memchr(text, 0, size) != NULL)
            return luaL_error(state, "Value expression result is too long or contains NUL.");
        memcpy(host->value_result, text, size);
        host->value_result[size] = 0;
        return 1;
    }
    int is_integer;
    lua_Integer result = lua_tointegerx(state, -1, &is_integer);
    if (!is_integer) return luaL_error(state, "Offset expression must return an integer.");
    lua_pushinteger(state, result);
    return 1;
}

typedef struct dd_scope {
    int top;
    unsigned limit;
    const char *expression, *description, *address_text, *old_value;
    int64_t record_id;
    uint64_t base;
    int offset_count, value_mode, value_capacity;
    char* value_result;
} dd_scope;

static int dd_enter(dd_lua* host, dd_scope* scope, unsigned budget, char* error, int error_size) {
    if (host->depth >= 32) {
        if (error_size > 0) snprintf(error, error_size, "Lua callback recursion exceeds 32 nested calls.");
        return 0;
    }
    *scope = (dd_scope){ lua_gettop(host->state), host->limit, host->expression, host->description,
        host->address_text, host->old_value, host->record_id, host->base, host->offset_count,
        host->value_mode, host->value_capacity, host->value_result };
    if (host->depth++ == 0) {
        host->ticks = 0; host->limit = budget; host->aborted = 0;
        host->output = host->output_storage; host->output_size = sizeof(host->output_storage); host->output_used = 0;
        lua_sethook(host->state, dd_budget, LUA_MASKCOUNT, 1000);
    } else if (host->ticks + budget < host->limit) host->limit = host->ticks + budget;
    return 1;
}
static void dd_leave(dd_lua* host, const dd_scope* scope, int status) {
    if (host->depth == 1 && host->emit) {
        if (host->output_used) host->emit(host->user, host->output, host->output_used, 0);
        if (status != LUA_OK) {
            size_t length;
            const char* error = lua_type(host->state, -1) == LUA_TSTRING ? lua_tolstring(host->state, -1, &length) : NULL;
            if (error) host->emit(host->user, error, length, 1);
            else host->emit(host->user, "Lua execution failed.", 21, 1);
        }
    }
    lua_settop(host->state, scope->top);
    if (--host->depth == 0) { lua_sethook(host->state, NULL, 0, 0); host->output = NULL; }
    host->limit = scope->limit;
    host->expression = scope->expression; host->description = scope->description;
    host->address_text = scope->address_text; host->old_value = scope->old_value;
    host->record_id = scope->record_id; host->base = scope->base; host->offset_count = scope->offset_count;
    host->value_mode = scope->value_mode; host->value_capacity = scope->value_capacity; host->value_result = scope->value_result;
}

__declspec(dllexport) int __cdecl dd_lua_eval(dd_lua* host, const char* expression, uint64_t base,
    int64_t record_id, const char* description, const char* address_text, int offset_count,
    int32_t* result, char* error, int error_size) {
    lua_State* state = host->state;
    dd_scope scope;
    if (!dd_enter(host, &scope, 20, error, error_size)) return 0;
    host->expression = expression; host->base = base; host->record_id = record_id;
    host->description = description; host->address_text = address_text; host->offset_count = offset_count;
    host->value_mode = 0;
    lua_pushcfunction(state, dd_evaluate);
    int status = lua_pcall(state, 0, 1, 0);
    if (status == LUA_OK) *result = (int32_t)(uint32_t)lua_tointeger(state, -1);
    else if (error_size > 0) {
        const char* message = lua_type(state, -1) == LUA_TSTRING ? lua_tostring(state, -1) : NULL;
        snprintf(error, (size_t)error_size, "%s", message ? message : "Lua expression failed.");
    }
    dd_leave(host, &scope, status);
    return status == LUA_OK;
}

__declspec(dllexport) int __cdecl dd_lua_eval_value(dd_lua* host, const char* expression, const char* old_value,
    uint64_t address, int64_t record_id, const char* description, const char* address_text, int offset_count,
    char* result, int capacity, char* error, int error_size) {
    lua_State* state = host->state;
    dd_scope scope;
    if (!dd_enter(host, &scope, 20, error, error_size)) return 0;
    host->expression = expression; host->old_value = old_value; host->base = address; host->record_id = record_id;
    host->description = description; host->address_text = address_text; host->offset_count = offset_count;
    host->value_mode = 1; host->value_result = result; host->value_capacity = capacity;
    lua_pushcfunction(state, dd_evaluate);
    int status = lua_pcall(state, 0, 1, 0);
    if (status != LUA_OK && error_size > 0) {
        const char* message = lua_type(state, -1) == LUA_TSTRING ? lua_tostring(state, -1) : NULL;
        snprintf(error, (size_t)error_size, "%s", message ? message : "Lua value expression failed.");
    }
    dd_leave(host, &scope, status);
    return status == LUA_OK;
}

static int dd_execute_script(lua_State* L) {
    dd_lua* host = dd_host(L);
    if (luaL_loadbufferx(L, host->script, strlen(host->script), "TableScript", "t") != LUA_OK) return lua_error(L);
    lua_call(L, 0, 0);
    return 0;
}
__declspec(dllexport) int __cdecl dd_lua_execute(dd_lua* host, const char* source, char* output, int output_size, int* output_length, char* error, int error_size) {
    lua_State* L = host->state;
    dd_scope scope;
    if (!dd_enter(host, &scope, 1000, error, error_size)) { *output_length = 0; return 0; }
    host->script = source;
    output[0] = 0;
    lua_pushcfunction(L, dd_execute_script);
    int status = lua_pcall(L, 0, 0, 0);
    if (status != LUA_OK && error_size > 0) {
        const char* message = lua_type(L, -1) == LUA_TSTRING ? lua_tostring(L, -1) : NULL;
        snprintf(error, (size_t)error_size, "%s", message ? message : "Table script failed.");
    }
    *output_length = host->output_used;
    if (*output_length >= output_size) *output_length = output_size - 1;
    memcpy(output, host->output, *output_length); output[*output_length] = 0;
    dd_leave(host, &scope, status); host->script = NULL;
    return status == LUA_OK;
}

__declspec(dllexport) int __cdecl dd_lua_record_event(dd_lua* host, int64_t id, int active, int before, int current,
    int* allowed, char* error, int error_size) {
    dd_scope scope;
    if (!dd_enter(host, &scope, 20, error, error_size)) return 0;
    lua_State* L = host->state;
    lua_pushcfunction(L, dd_invoke_record_event);
    lua_pushinteger(L, id); lua_pushboolean(L, active); lua_pushboolean(L, before); lua_pushboolean(L, current);
    int status = lua_pcall(L, 4, 1, 0);
    if (status == LUA_OK) *allowed = lua_toboolean(L, -1);
    else if (error_size > 0) {
        const char* message = lua_type(L, -1) == LUA_TSTRING ? lua_tostring(L, -1) : NULL;
        snprintf(error, error_size, "%s", message ? message : "MemoryRecord callback failed.");
    }
    dd_leave(host, &scope, status); return status == LUA_OK;
}

__declspec(dllexport) void __cdecl dd_lua_bind_output(dd_lua* host, dd_output callback) { host->emit = callback; }
__declspec(dllexport) int __cdecl dd_lua_custom(dd_lua* host, dd_custom_request* request, char* error, int error_size) {
    dd_scope scope;
    if (!dd_enter(host, &scope, 20, error, error_size)) return 0;
    lua_State* L = host->state;
    lua_pushcfunction(L, dd_custom_operation); lua_pushlightuserdata(L, request);
    int status = lua_pcall(L, 1, 0, 0);
    if (status != LUA_OK && error_size > 0) {
        const char* message = lua_type(L, -1) == LUA_TSTRING ? lua_tostring(L, -1) : NULL;
        snprintf(error, error_size, "%s", message ? message : "Custom type conversion failed.");
    }
    dd_leave(host, &scope, status); return status == LUA_OK;
}
__declspec(dllexport) int __cdecl dd_lua_record_destroy(dd_lua* host, int64_t id, char* error, int error_size) {
    dd_scope scope;
    if (!dd_enter(host, &scope, 20, error, error_size)) return 0;
    lua_State* L = host->state;
    lua_pushcfunction(L, dd_invoke_record_destroy); lua_pushinteger(L, id);
    int status = lua_pcall(L, 1, 0, 0);
    if (status != LUA_OK && error_size > 0) {
        const char* message = lua_type(L, -1) == LUA_TSTRING ? lua_tostring(L, -1) : NULL;
        snprintf(error, error_size, "%s", message ? message : "OnDestroy callback failed.");
    }
    dd_leave(host, &scope, status); return status == LUA_OK;
}
