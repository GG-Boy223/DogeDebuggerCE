#include "lua_host.h"
#include <string.h>
#include <stdio.h>

#define DD_OBJECT "Doge.TableObject"
#define DD_MAX_BYTES (64 * 1024 * 1024)
enum { F_CREATE = 1, F_FIND, F_DELETE, F_NAME, F_SET_NAME, F_TEMP, F_SET_TEMP,
    F_SIZE, F_SET_SIZE, F_POSITION, F_SET_POSITION, F_READ, F_WRITE, F_CLEAR,
    F_LOAD, F_SAVE, F_COPY };
enum { M_DATA = 100, M_DELETE, M_SAVE, M_LOAD, M_SAVE_NOERROR, M_LOAD_NOERROR,
    M_CLEAR, M_COPY, M_READ, M_WRITE, M_READ_BYTE, M_READ_WORD, M_READ_DWORD,
    M_READ_QWORD, M_READ_FLOAT, M_READ_DOUBLE, M_WRITE_BYTE, M_WRITE_WORD,
    M_WRITE_DWORD, M_WRITE_QWORD, M_WRITE_FLOAT, M_WRITE_DOUBLE, M_READ_STRING,
    M_WRITE_STRING, M_READ_ANSI, M_WRITE_ANSI, M_DESTROY };
typedef struct dd_object { int64_t id; int stream; } dd_object;

static int invoke(lua_State* L, int op, int64_t id, int64_t arg, int64_t second,
    const void* input, int input_size, void* output, int capacity, int64_t* result, int noerror) {
    dd_lua* host = dd_host(L);
    char error[2048] = { 0 };
    if (!host->file) return luaL_error(L, "No address table is bound to this Lua state.");
    int ok = host->file(host->user, op, id, arg, second, input, input_size, output, capacity, result, error, sizeof(error));
    if (!ok) {
        if (noerror) { lua_pushboolean(L, 0); lua_pushstring(L, error); return 0; }
        return luaL_error(L, "%s", error);
    }
    return 1;
}
static int64_t call(lua_State* L, int op, int64_t id, int64_t arg, int64_t second,
    const void* input, int input_size, void* output, int capacity) {
    int64_t result = 0;
    invoke(L, op, id, arg, second, input, input_size, output, capacity, &result, 0);
    return result;
}
static int count(lua_State* L, int index) {
    lua_Integer n = luaL_checkinteger(L, index);
    luaL_argcheck(L, n >= 0 && n <= DD_MAX_BYTES, index, "stream range must be between 0 and 64 MiB");
    return (int)n;
}
static void push_object(lua_State* L, int64_t id, int stream) {
    dd_object* object = (dd_object*)lua_newuserdatauv(L, sizeof(dd_object), 0);
    object->id = id; object->stream = stream;
    luaL_setmetatable(L, DD_OBJECT);
}
static int create_file(lua_State* L) {
    size_t name_size, path_size = 0;
    const char* name = luaL_checklstring(L, 1, &name_size);
    const char* path = lua_isnoneornil(L, 2) ? "" : luaL_checklstring(L, 2, &path_size);
    if (name_size + path_size > 65536 || memchr(name, 0, name_size) || memchr(path, 0, path_size))
        return luaL_error(L, "Invalid table file name/path length or NUL.");
    char* request = (char*)lua_newuserdatauv(L, name_size + path_size + 1, 0);
    memcpy(request, name, name_size); request[name_size] = 0; memcpy(request + name_size + 1, path, path_size);
    int64_t id = call(L, F_CREATE, 0, 0, 0, request, (int)(name_size + path_size + 1), NULL, 0);
    push_object(L, id, 0); return 1;
}
static int find_file(lua_State* L) {
    if (lua_gettop(L) == 0) { lua_pushnil(L); return 1; }
    size_t size; const char* name = luaL_checklstring(L, -1, &size);
    if (size > 65536) return luaL_error(L, "Table file name is too long.");
    int64_t id = call(L, F_FIND, 0, 0, 0, name, (int)size, NULL, 0);
    if (id) push_object(L, id, 0); else lua_pushnil(L);
    return 1;
}
static int object_method(lua_State* L) {
    int method = (int)lua_tointeger(L, lua_upvalueindex(2));
    dd_object* object = (dd_object*)luaL_testudata(L, lua_upvalueindex(1), DD_OBJECT);
    dd_object local;
    if (object) {
        if (lua_rawequal(L, 1, lua_upvalueindex(1)) && (method != M_COPY || lua_gettop(L) == 3)) lua_remove(L, 1);
    } else {
        local = *(dd_object*)luaL_checkudata(L, 1, DD_OBJECT);
        luaL_argcheck(L, !local.stream, 1, "expected a TableFile, not its protected stream");
        lua_remove(L, 1); object = &local;
    }
    int64_t id = object->id;
    call(L, F_SIZE, id, 0, 0, NULL, 0, NULL, 0);
    if (method == M_DATA) { push_object(L, id, 1); return 1; }
    if (method == M_DESTROY && object->stream) return luaL_error(L, "You may not destroy this stream manually. Destroy the TableFile instead.");
    if (method == M_DELETE || method == M_DESTROY) { call(L, F_DELETE, id, 0, 0, NULL, 0, NULL, 0); return 0; }
    if (method == M_CLEAR) { call(L, F_CLEAR, id, 0, 0, NULL, 0, NULL, 0); return 0; }
    if (method == M_SAVE || method == M_LOAD || method == M_SAVE_NOERROR || method == M_LOAD_NOERROR) {
        size_t size = 0;
        const char* path = method == M_SAVE && !object->stream && lua_gettop(L) == 0 ? "" : luaL_checklstring(L, 1, &size);
        if (size > 65536) return luaL_error(L, "File path is too long.");
        int saving = method == M_SAVE || method == M_SAVE_NOERROR;
        int noerror = method == M_SAVE_NOERROR || method == M_LOAD_NOERROR;
        int64_t result = 0;
        if (!invoke(L, saving ? F_SAVE : F_LOAD, id, !object->stream, 0, path, (int)size, NULL, 0, &result, noerror)) return 2;
        if (noerror) { lua_pushboolean(L, 1); return 1; }
        return 0;
    }
    if (method == M_COPY) {
        dd_object* source = (dd_object*)luaL_checkudata(L, 1, DD_OBJECT);
        luaL_argcheck(L, source->stream, 1, "expected a stream");
        call(L, F_COPY, id, source->id, count(L, 2), NULL, 0, NULL, 0); return 0;
    }
    if (method >= M_READ_BYTE && method <= M_READ_DOUBLE) {
        int width = method == M_READ_BYTE ? 1 : method == M_READ_WORD ? 2 : method == M_READ_DWORD || method == M_READ_FLOAT ? 4 : 8;
        uint64_t bits = 0; call(L, F_READ, id, width, 1, NULL, 0, &bits, width);
        if (method == M_READ_FLOAT) { float value; memcpy(&value, &bits, 4); lua_pushnumber(L, value); }
        else if (method == M_READ_DOUBLE) { double value; memcpy(&value, &bits, 8); lua_pushnumber(L, value); }
        else lua_pushinteger(L, (lua_Integer)bits);
        return 1;
    }
    if (method >= M_WRITE_BYTE && method <= M_WRITE_DOUBLE) {
        int width = method == M_WRITE_BYTE ? 1 : method == M_WRITE_WORD ? 2 : method == M_WRITE_DWORD || method == M_WRITE_FLOAT ? 4 : 8;
        uint64_t bits = 0;
        if (method == M_WRITE_FLOAT) { float value = (float)luaL_checknumber(L, 1); memcpy(&bits, &value, 4); }
        else if (method == M_WRITE_DOUBLE) { double value = luaL_checknumber(L, 1); memcpy(&bits, &value, 8); }
        else bits = (uint64_t)luaL_checkinteger(L, 1);
        call(L, F_WRITE, id, 0, 0, &bits, width, NULL, 0); return 0;
    }
    if (method == M_READ || method == M_READ_STRING || method == M_READ_ANSI) {
        int size;
        if (method == M_READ_ANSI) {
            uint32_t length = 0; call(L, F_READ, id, 4, 1, NULL, 0, &length, 4);
            if (length > DD_MAX_BYTES) return luaL_error(L, "String length exceeds the stream limit.");
            size = (int)length;
        } else size = count(L, 1);
        char* buffer = (char*)lua_newuserdatauv(L, (size_t)size, 0);
        int read = (int)call(L, F_READ, id, size, method != M_READ, NULL, 0, buffer, size);
        if (method == M_READ) {
            lua_createtable(L, read, 0);
            for (int i = 0; i < read; ++i) { lua_pushinteger(L, (unsigned char)buffer[i]); lua_rawseti(L, -2, i + 1); }
        } else {
            // CE consumes the requested bytes but lua_pushstring truncates at NUL.
            const char* end = (const char*)memchr(buffer, 0, read);
            lua_pushlstring(L, buffer, end ? (size_t)(end - buffer) : (size_t)read);
        }
        return 1;
    }
    if (method == M_WRITE) {
        luaL_checktype(L, 1, LUA_TTABLE);
        size_t length = lua_rawlen(L, 1);
        if (!lua_isnoneornil(L, 2)) { int requested = count(L, 2); if ((size_t)requested < length) length = requested; }
        if (length > DD_MAX_BYTES) return luaL_error(L, "Byte array exceeds the stream limit.");
        unsigned char* bytes = (unsigned char*)lua_newuserdatauv(L, length, 0);
        for (size_t i = 0; i < length; ++i) { lua_rawgeti(L, 1, i + 1); bytes[i] = (unsigned char)luaL_checkinteger(L, -1); lua_pop(L, 1); }
        call(L, F_WRITE, id, 0, 0, bytes, (int)length, NULL, 0); return 0;
    }
    if (method == M_WRITE_STRING || method == M_WRITE_ANSI) {
        size_t length; const char* text = luaL_checklstring(L, 1, &length);
        // CE Lua_ToString converts through a NUL-terminated Pascal string.
        // Binary payloads belong to stream.write's byte table API.
        const char* zero = (const char*)memchr(text, 0, length);
        if (zero) length = (size_t)(zero - text);
        int prefix = method == M_WRITE_ANSI ? 4 : 0;
        int terminator = method == M_WRITE_STRING && lua_toboolean(L, 2);
        if (length > DD_MAX_BYTES - prefix - terminator) return luaL_error(L, "String exceeds the stream limit.");
        char* bytes = (char*)lua_newuserdatauv(L, length + prefix + terminator, 0);
        uint32_t size = (uint32_t)length;
        if (prefix) memcpy(bytes, &size, 4);
        memcpy(bytes + prefix, text, length); if (terminator) bytes[prefix + length] = 0;
        call(L, F_WRITE, id, 0, 0, bytes, (int)length + prefix + terminator, NULL, 0); return 0;
    }
    return luaL_error(L, "Unknown stream method.");
}
typedef struct method_entry { const char* name; int method; int stream; } method_entry;
static const method_entry methods[] = {
    { "getData", M_DATA, 0 }, { "delete", M_DELETE, 0 }, { "saveToFile", M_SAVE, -1 },
    { "destroy", M_DESTROY, -1 }, { "loadFromFile", M_LOAD, 1 }, { "saveToFileNoError", M_SAVE_NOERROR, 1 },
    { "loadFromFileNoError", M_LOAD_NOERROR, 1 }, { "clear", M_CLEAR, 1 }, { "copyFrom", M_COPY, 1 },
    { "read", M_READ, 1 }, { "write", M_WRITE, 1 }, { "readByte", M_READ_BYTE, 1 }, { "readWord", M_READ_WORD, 1 },
    { "readDword", M_READ_DWORD, 1 }, { "readQword", M_READ_QWORD, 1 }, { "readFloat", M_READ_FLOAT, 1 },
    { "readDouble", M_READ_DOUBLE, 1 }, { "writeByte", M_WRITE_BYTE, 1 }, { "writeWord", M_WRITE_WORD, 1 },
    { "writeDword", M_WRITE_DWORD, 1 }, { "writeQword", M_WRITE_QWORD, 1 }, { "writeFloat", M_WRITE_FLOAT, 1 },
    { "writeDouble", M_WRITE_DOUBLE, 1 }, { "readString", M_READ_STRING, 1 }, { "writeString", M_WRITE_STRING, 1 },
    { "readAnsiString", M_READ_ANSI, 1 }, { "writeAnsiString", M_WRITE_ANSI, 1 }, { NULL, 0, 0 }
};
static int object_index(lua_State* L) {
    dd_object* object = (dd_object*)luaL_checkudata(L, 1, DD_OBJECT);
    const char* key = luaL_checkstring(L, 2);
    if (!object->stream && _stricmp(key, "name") == 0) {
        char* name = (char*)lua_newuserdatauv(L, 65536, 0);
        int size = (int)call(L, F_NAME, object->id, 0, 0, NULL, 0, name, 65536);
        lua_pushlstring(L, name, size); return 1;
    }
    if (!object->stream && _stricmp(key, "stream") == 0) { call(L, F_SIZE, object->id, 0, 0, NULL, 0, NULL, 0); push_object(L, object->id, 1); return 1; }
    if (!object->stream && _stricmp(key, "doNotSave") == 0) { lua_pushboolean(L, (int)call(L, F_TEMP, object->id, 0, 0, NULL, 0, NULL, 0)); return 1; }
    if (object->stream && (_stricmp(key, "Size") == 0 || _stricmp(key, "Position") == 0)) {
        lua_pushinteger(L, call(L, _stricmp(key, "Size") == 0 ? F_SIZE : F_POSITION, object->id, 0, 0, NULL, 0, NULL, 0)); return 1;
    }
    for (const method_entry* m = methods; m->name; ++m) if (strcmp(key, m->name) == 0 && (m->stream < 0 || m->stream == object->stream)) {
        lua_pushvalue(L, 1); lua_pushinteger(L, m->method); lua_pushcclosure(L, object_method, 2); return 1;
    }
    lua_pushnil(L); return 1;
}
static int object_newindex(lua_State* L) {
    dd_object* object = (dd_object*)luaL_checkudata(L, 1, DD_OBJECT);
    const char* key = luaL_checkstring(L, 2);
    if (!object->stream && _stricmp(key, "name") == 0) {
        size_t size; const char* name = luaL_checklstring(L, 3, &size);
        if (size > 65536) return luaL_error(L, "Name is too long.");
        call(L, F_SET_NAME, object->id, 0, 0, name, (int)size, NULL, 0); return 0;
    }
    if (!object->stream && _stricmp(key, "doNotSave") == 0) { call(L, F_SET_TEMP, object->id, lua_toboolean(L, 3), 0, NULL, 0, NULL, 0); return 0; }
    if (object->stream && (_stricmp(key, "Size") == 0 || _stricmp(key, "Position") == 0)) {
        call(L, _stricmp(key, "Size") == 0 ? F_SET_SIZE : F_SET_POSITION, object->id, count(L, 3), 0, NULL, 0, NULL, 0); return 0;
    }
    return luaL_error(L, "Unknown or read-only property: %s", key);
}
static int object_equal(lua_State* L) {
    dd_object* a = (dd_object*)luaL_checkudata(L, 1, DD_OBJECT);
    dd_object* b = (dd_object*)luaL_checkudata(L, 2, DD_OBJECT);
    lua_pushboolean(L, a->id == b->id && a->stream == b->stream); return 1;
}
void dd_initialize_files(lua_State* L) {
    luaL_newmetatable(L, DD_OBJECT);
    lua_pushcfunction(L, object_index); lua_setfield(L, -2, "__index");
    lua_pushcfunction(L, object_newindex); lua_setfield(L, -2, "__newindex");
    lua_pushcfunction(L, object_equal); lua_setfield(L, -2, "__eq");
    lua_pushliteral(L, "TableFile/Stream"); lua_setfield(L, -2, "__metatable"); lua_pop(L, 1);
    lua_pushcfunction(L, create_file); lua_setglobal(L, "createTableFile");
    lua_pushcfunction(L, find_file); lua_setglobal(L, "findTableFile");
    const char* names[] = { "tablefile_getData", "tablefile_delete", "tablefile_saveToFile" };
    int operations[] = { M_DATA, M_DELETE, M_SAVE };
    for (int i = 0; i < 3; ++i) { lua_pushnil(L); lua_pushinteger(L, operations[i]); lua_pushcclosure(L, object_method, 2); lua_setglobal(L, names[i]); }
}

__declspec(dllexport) void __cdecl dd_lua_bind_files(dd_lua* host, dd_file_call callback, dd_cancelled cancelled) {
    host->file = callback; host->cancelled = cancelled;
}
