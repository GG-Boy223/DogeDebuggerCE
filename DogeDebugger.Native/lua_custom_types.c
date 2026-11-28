#include <windows.h>
#include <string.h>
#include <math.h>
#include <limits.h>
#include "lua_host.h"

#define CT_META "Doge.CustomType"
#define CT_NAMES "dd.custom.names"
#define CT_IDS "dd.custom.ids"
#define CT_MAX_BYTES 65536
#define CT_MAX_TEXT 1048576
typedef struct custom_type { int64_t id, revision; int size, kind, alignment, removed, busy, leases; } custom_type;

static custom_type* ct_check(lua_State* L, int index) {
    custom_type* type = (custom_type*)luaL_checkudata(L, index, CT_META);
    if (type->removed) luaL_error(L, "This custom type has been removed or replaced.");
    return type;
}
static void ct_key(lua_State* L, const char* name, size_t length) {
    wchar_t wide[513], upper[513];
    if (length == 0 || length > 512 || memchr(name, 0, length)) luaL_error(L, "Custom type name must contain 1-512 UTF-8 bytes and no NUL.");
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, name, (int)length, wide, 512);
    if (!count) luaL_error(L, "Invalid UTF-8 custom type name.");
    for (int i = 0; i < count; ++i) if (wide[i] < 32) luaL_error(L, "Custom type names cannot contain control characters.");
    int mapped = LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_UPPERCASE, wide, count, upper, 512, NULL, NULL, 0);
    if (!mapped) luaL_error(L, "Cannot normalize the custom type name.");
    lua_pushlstring(L, (const char*)upper, mapped * sizeof(wchar_t));
}
static int ct_lookup(lua_State* L, const char* name, size_t length) {
    lua_getfield(L, LUA_REGISTRYINDEX, CT_NAMES); ct_key(L, name, length); lua_rawget(L, -2); lua_remove(L, -2);
    return !lua_isnil(L, -1);
}
static void ct_name_entry(lua_State* L, int object, int remove) {
    object = lua_absindex(L, object);
    lua_getfield(L, LUA_REGISTRYINDEX, CT_NAMES); lua_getiuservalue(L, object, 1);
    size_t length; const char* name = lua_tolstring(L, -1, &length); ct_key(L, name, length); lua_remove(L, -2);
    if (remove) lua_pushnil(L); else lua_pushvalue(L, object);
    lua_rawset(L, -3); lua_pop(L, 1);
}
static void ct_retire(lua_State* L, int object) {
    custom_type* type = ct_check(L, object);
    if (type->busy || type->leases) luaL_error(L, "Cannot replace or remove a custom type during conversion or scanning.");
    ct_name_entry(L, object, 1);
    lua_getfield(L, LUA_REGISTRYINDEX, CT_IDS); lua_pushnil(L); lua_rawseti(L, -2, type->id); lua_pop(L, 1);
    type->removed = 1;
}
static void ct_function(lua_State* L, int index) {
    if (lua_type(L, index) == LUA_TSTRING) lua_getglobal(L, lua_tostring(L, index)); else lua_pushvalue(L, index);
    if (!lua_isfunction(L, -1)) luaL_error(L, "Custom type conversion must be a function or the name of an existing function.");
}
static void ct_normalize_value(lua_State* L, int index, int kind) {
    if (kind == 0) {
        lua_Integer integer = luaL_checkinteger(L, index);
        lua_pushinteger(L, (int32_t)(uint32_t)integer);
    } else if (kind == 1) lua_pushnumber(L, (float)luaL_checknumber(L, index));
    else {
        size_t size; const char* text = luaL_checklstring(L, index, &size);
        if (size > CT_MAX_TEXT) luaL_error(L, "Custom string exceeds 1 MiB.");
        lua_pushlstring(L, text, size);
    }
}
static int ct_call(lua_State* L, int object, int reverse, const unsigned char* input, const char* text,
    int text_size, uint64_t address, unsigned char* output) {
    object = lua_absindex(L, object); custom_type* type = ct_check(L, object);
    if (type->busy) return luaL_error(L, "Recursive custom type conversion.");
    int base = lua_gettop(L);
    luaL_checkstack(L, type->size + 8, "Custom type byte arguments exceed the Lua stack limit.");
    lua_getiuservalue(L, object, reverse ? 3 : 2);
    int arguments;
    if (!reverse) {
        for (int i = 0; i < type->size; ++i) lua_pushinteger(L, input[i]);
        lua_pushinteger(L, (lua_Integer)address); arguments = type->size + 1;
    } else {
        if (type->kind == 0) { int32_t value; memcpy(&value, input, 4); lua_pushinteger(L, value); }
        else if (type->kind == 1) { float value; memcpy(&value, input, 4); lua_pushnumber(L, value); }
        else lua_pushlstring(L, text, text_size);
        lua_pushinteger(L, (lua_Integer)address); arguments = 2;
    }
    type->busy++;
    int status = lua_pcall(L, arguments, reverse ? LUA_MULTRET : 1, 0);
    type->busy--;
    if (dd_host(L)->aborted) return luaL_error(L, "%s", dd_host(L)->abort_reason);
    if (status != LUA_OK) return lua_error(L);
    if (!reverse) { ct_normalize_value(L, -1, type->kind); lua_replace(L, base + 1); lua_settop(L, base + 1); return 1; }
    int count = lua_gettop(L) - base, table = count == 1 && lua_istable(L, base + 1);
    if (table ? lua_rawlen(L, base + 1) != (size_t)type->size : count != type->size)
        return luaL_error(L, "Custom reverse conversion must return exactly %d bytes as a table or multiple values.", type->size);
    for (int i = 0; i < type->size; ++i) {
        if (table) lua_rawgeti(L, base + 1, i + 1);
        lua_Integer value = luaL_checkinteger(L, table ? -1 : base + i + 1);
        if (value < 0 || value > 255) return luaL_error(L, "Custom reverse conversion returned a byte outside 0..255.");
        output[i] = (unsigned char)value;
        if (table) lua_pop(L, 1);
    }
    lua_settop(L, base); return 0;
}
static int ct_method(lua_State* L) {
    custom_type* type = ct_check(L, lua_upvalueindex(1));
    int method = (int)lua_tointeger(L, lua_upvalueindex(2));
    if (lua_rawequal(L, 1, lua_upvalueindex(1))) lua_remove(L, 1);
    if (method == 2) { lua_pushvalue(L, lua_upvalueindex(1)); ct_retire(L, -1); return 0; }
    uint64_t address = (uint64_t)luaL_optinteger(L, 2, 0);
    unsigned char* bytes = (unsigned char*)lua_newuserdatauv(L, type->size, 0);
    lua_pushvalue(L, lua_upvalueindex(1)); int object = lua_gettop(L);
    if (method == 0) {
        luaL_checktype(L, 1, LUA_TTABLE);
        if (lua_rawlen(L, 1) != (size_t)type->size) return luaL_error(L, "Byte table length must equal the custom type byte size.");
        for (int i = 0; i < type->size; ++i) {
            lua_rawgeti(L, 1, i + 1); lua_Integer value = luaL_checkinteger(L, -1);
            if (value < 0 || value > 255) return luaL_error(L, "Byte table entries must be integers in 0..255.");
            bytes[i] = (unsigned char)value; lua_pop(L, 1);
        }
        return ct_call(L, object, 0, bytes, NULL, 0, address, NULL);
    }
    unsigned char number[4]; size_t text_size = 0; const char* text = NULL;
    if (type->kind == 0) { int32_t value = (int32_t)(uint32_t)luaL_checkinteger(L, 1); memcpy(number, &value, 4); }
    else if (type->kind == 1) { float value = (float)luaL_checknumber(L, 1); memcpy(number, &value, 4); }
    else { text = luaL_checklstring(L, 1, &text_size); if (text_size > CT_MAX_TEXT) return luaL_error(L, "Custom string exceeds 1 MiB."); }
    ct_call(L, object, 1, number, text, (int)text_size, address, bytes);
    lua_createtable(L, type->size, 0);
    for (int i = 0; i < type->size; ++i) { lua_pushinteger(L, bytes[i]); lua_rawseti(L, -2, i + 1); }
    return 1;
}
static int ct_index(lua_State* L) {
    custom_type* type = ct_check(L, 1); const char* key = luaL_checkstring(L, 2);
    if (!_stricmp(key, "name")) { lua_getiuservalue(L, 1, 1); return 1; }
    if (!_stricmp(key, "byteSize")) { lua_pushinteger(L, type->size); return 1; }
    if (!_stricmp(key, "preferedAlignment") || !_stricmp(key, "preferredAlignment")) { lua_pushinteger(L, type->alignment); return 1; }
    if (!_stricmp(key, "scriptUsesFloat")) { lua_pushboolean(L, type->kind == 1); return 1; }
    if (!_stricmp(key, "scriptUsesString")) { lua_pushboolean(L, type->kind == 2); return 1; }
    if (!_stricmp(key, "CustomTypeType")) { lua_pushinteger(L, 1); return 1; }
    const char* methods[] = { "byteTableToValue", "valueToByteTable", "destroy", "remove" };
    for (int i = 0; i < 4; ++i) if (!strcmp(key, methods[i])) {
        lua_pushvalue(L, 1); lua_pushinteger(L, i > 2 ? 2 : i); lua_pushcclosure(L, ct_method, 2); return 1;
    }
    lua_pushnil(L); return 1;
}
static int ct_newindex(lua_State* L) {
    custom_type* type = ct_check(L, 1); const char* key = luaL_checkstring(L, 2);
    if (type->busy || type->leases) return luaL_error(L, "Cannot modify a custom type during conversion or scanning.");
    if (!_stricmp(key, "name")) {
        size_t length; const char* name = luaL_checklstring(L, 3, &length);
        if (ct_lookup(L, name, length) && !lua_rawequal(L, -1, 1)) return luaL_error(L, "A custom type with this name already exists.");
        lua_pop(L, 1); ct_name_entry(L, 1, 1); lua_pushvalue(L, 3); lua_setiuservalue(L, 1, 1); ct_name_entry(L, 1, 0);
    } else if (!_stricmp(key, "scriptUsesFloat")) type->kind = lua_toboolean(L, 3) ? 1 : type->kind == 1 ? 0 : type->kind;
    else if (!_stricmp(key, "scriptUsesString")) type->kind = lua_toboolean(L, 3) ? 2 : type->kind == 2 ? 0 : type->kind;
    else if (!_stricmp(key, "preferedAlignment") || !_stricmp(key, "preferredAlignment")) {
        lua_Integer value = luaL_checkinteger(L, 3);
        if (value <= 0 || value > INT_MAX) return luaL_error(L, "Custom alignment must be a positive Int32.");
        type->alignment = (int)value;
    } else return luaL_error(L, "Custom type property is unknown or read-only: %s", key);
    type->revision++; return 0;
}
static int ct_register(lua_State* L) {
    int is_float = lua_toboolean(L, 5);
    size_t length; const char* name = luaL_checklstring(L, 1, &length);
    lua_Integer size = luaL_checkinteger(L, 2);
    if (size < 1 || size > CT_MAX_BYTES) return luaL_error(L, "Custom type byte count must be 1..65536.");
    ct_key(L, name, length); lua_pop(L, 1);
    ct_function(L, 3); int decode = lua_gettop(L); ct_function(L, 4); int encode = lua_gettop(L);
    int old = 0;
    if (ct_lookup(L, name, length)) {
        old = lua_gettop(L); custom_type* existing = ct_check(L, old);
        if (existing->busy || existing->leases) return luaL_error(L, "Cannot replace an active custom type conversion or scan.");
    } else lua_pop(L, 1);
    lua_getfield(L, LUA_REGISTRYINDEX, CT_IDS); int registry = lua_gettop(L), count = 0;
    lua_pushnil(L); while (lua_next(L, registry)) { count++; lua_pop(L, 1); }
    if (!old && count >= 128) return luaL_error(L, "This Lua state already has 128 custom types.");
    lua_getfield(L, LUA_REGISTRYINDEX, "dd.custom.next"); int64_t id = lua_tointeger(L, -1) + 1; lua_pop(L, 1);
    custom_type* type = (custom_type*)lua_newuserdatauv(L, sizeof(custom_type), 3);
    *type = (custom_type){ id, 1, (int)size, is_float ? 1 : 0, 1, 0, 0 };
    luaL_setmetatable(L, CT_META); int object = lua_gettop(L);
    lua_pushvalue(L, 1); lua_setiuservalue(L, object, 1);
    lua_pushvalue(L, decode); lua_setiuservalue(L, object, 2); lua_pushvalue(L, encode); lua_setiuservalue(L, object, 3);
    if (old) ct_retire(L, old);
    ct_name_entry(L, object, 0); lua_pushvalue(L, object); lua_rawseti(L, registry, id);
    lua_pushinteger(L, id); lua_setfield(L, LUA_REGISTRYINDEX, "dd.custom.next");
    lua_pushvalue(L, object); return 1;
}
static int ct_get(lua_State* L) { size_t length; const char* name = luaL_checklstring(L, 1, &length); ct_lookup(L, name, length); return 1; }

static void ct_describe(lua_State* L, int object, dd_custom_request* request) {
    custom_type* type = ct_check(L, object); lua_getiuservalue(L, object, 1);
    size_t length; const char* name = lua_tolstring(L, -1, &length);
    if (request->capacity - request->written < (int)length + 32) luaL_error(L, "Custom type metadata output is too small.");
    unsigned char* output = (unsigned char*)request->output + request->written;
    int name_size = (int)length;
    memcpy(output, &type->id, 8); memcpy(output + 8, &type->revision, 8);
    memcpy(output + 16, &type->size, 4); memcpy(output + 20, &type->kind, 4);
    memcpy(output + 24, &type->alignment, 4); memcpy(output + 28, &name_size, 4); memcpy(output + 32, name, length);
    request->written += 32 + name_size; lua_pop(L, 1);
}
int dd_custom_operation(lua_State* L) {
    dd_custom_request* request = (dd_custom_request*)lua_touserdata(L, 1); request->written = 0;
    if (request->operation == 0) {
        if (!ct_lookup(L, (const char*)request->input, request->input_size)) return luaL_error(L, "Custom type is not registered in this table Lua state.");
        ct_describe(L, lua_gettop(L), request); return 0;
    }
    lua_getfield(L, LUA_REGISTRYINDEX, CT_IDS);
    if (request->operation == 1) {
        int registry = lua_gettop(L); lua_pushnil(L);
        while (lua_next(L, registry)) { ct_describe(L, lua_gettop(L), request); lua_pop(L, 1); }
        return 0;
    }
    lua_rawgeti(L, -1, request->id); int object = lua_gettop(L); custom_type* type = ct_check(L, object);
    if (type->revision != request->revision) return luaL_error(L, "Custom type definition changed during the operation.");
    if (request->operation == 4) { type->leases++; return 0; }
    if (request->operation == 5) { if (type->leases <= 0) return luaL_error(L, "Unbalanced custom scan lease."); type->leases--; return 0; }
    if (request->operation == 2) {
        if (request->input_size != type->size) return luaL_error(L, "Incomplete custom type backing bytes.");
        ct_call(L, object, 0, request->input, NULL, 0, request->address, NULL);
        if (type->kind == 2) {
            size_t length; const char* text = lua_tolstring(L, -1, &length);
            if (length > (size_t)request->capacity) return luaL_error(L, "Custom string result exceeds output capacity.");
            memcpy(request->output, text, length); request->written = (int)length;
        } else {
            if (request->capacity < 4) return luaL_error(L, "Custom numeric output is too small.");
            if (type->kind == 0) { int32_t number = (int32_t)lua_tointeger(L, -1); memcpy(request->output, &number, 4); }
            else { float number = (float)lua_tonumber(L, -1); memcpy(request->output, &number, 4); }
            request->written = 4;
        }
    } else if (request->operation == 3) {
        if (request->capacity < type->size || (type->kind != 2 && request->input_size != 4)) return luaL_error(L, "Invalid custom reverse-conversion buffer.");
        ct_call(L, object, 1, request->input, request->input, request->input_size, request->address, request->output);
        request->written = type->size;
    } else return luaL_error(L, "Unknown custom type operation.");
    return 0;
}
void dd_initialize_custom_types(lua_State* L) {
    luaL_newmetatable(L, CT_META);
    lua_pushcfunction(L, ct_index); lua_setfield(L, -2, "__index"); lua_pushcfunction(L, ct_newindex); lua_setfield(L, -2, "__newindex");
    lua_pushliteral(L, "CustomType"); lua_setfield(L, -2, "__metatable"); lua_pop(L, 1);
    lua_newtable(L); lua_setfield(L, LUA_REGISTRYINDEX, CT_NAMES); lua_newtable(L); lua_setfield(L, LUA_REGISTRYINDEX, CT_IDS);
    lua_pushinteger(L, 0); lua_setfield(L, LUA_REGISTRYINDEX, "dd.custom.next");
    lua_pushcfunction(L, ct_register); lua_setglobal(L, "registerCustomTypeLua"); lua_pushcfunction(L, ct_get); lua_setglobal(L, "getCustomType");
}
