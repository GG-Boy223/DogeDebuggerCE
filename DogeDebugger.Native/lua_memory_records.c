#include "lua_host.h"
#include <string.h>

#define MR_META "Doge.MemoryRecord"
#define MR_TEXT (4 * 1024 * 1024 + 1024)
enum { R_COUNT = 1, R_INDEX, R_DESCRIPTION, R_ID, R_CREATE, R_GET, R_SET, R_CHILD,
    R_OFFSET, R_SET_OFFSET, R_OFFSET_TEXT, R_SET_OFFSET_TEXT, R_APPEND, R_DELETE,
    R_REINTERPRET, R_ADDRESS, R_BEGIN, R_END, R_NUMBER, R_SET_NUMBER, R_FREEZE, R_UNFREEZE, R_TEXT, R_COPY_TEXT, R_RELEASE_TEXT, R_BASE,
    R_SELECTED_RECORD, R_SELECT_RECORD, R_SELECTED_AT, R_SELECTION_COUNT, R_SELECTED_RECORDS };
enum { P_ID = 1, P_DESCRIPTION, P_ADDRESS, P_CURRENT, P_TYPE, P_VALUE, P_ACTIVE, P_OFFSETS,
    P_COUNT, P_PARENT, P_HEX, P_SIGNED, P_GROUP, P_ADDRESS_GROUP, P_SCRIPT,
    P_STRING_SIZE, P_UNICODE, P_CODEPAGE, P_BIT_START, P_BIT_SIZE, P_AOB_SIZE, P_INCREASE, P_DECREASE, P_COLOR, P_SELECTED, P_CUSTOM_NAME };
enum { K_RECORD, K_LIST, K_RECORDS, K_CHILDREN, K_OFFSETS, K_OFFSET_TEXT, K_STRING, K_BINARY, K_AOB };
enum { T_INTEGER, T_TEXT, T_BOOLEAN, T_RECORD };
enum { M_GET = 100, M_SET, M_GET_ADDRESS, M_SET_ADDRESS, M_NUMBER, M_SET_NUMBER, M_OLD_ADDRESS, M_OLD_SET_ADDRESS, M_EVENT, M_SELECTED_RECORDS };
typedef struct mr_object { int64_t id; int kind; } mr_object;
static int text_release(lua_State* L) {
    int64_t* ticket = (int64_t*)lua_touserdata(L, 1);
    dd_lua* host = dd_host(L);
    if (*ticket && host->records) {
        int64_t ignored = 0; char error[8];
        host->records(host->user, R_RELEASE_TEXT, *ticket, 0, 0, NULL, 0, NULL, 0, &ignored, error, sizeof(error));
        *ticket = 0;
    }
    return 0;
}
typedef struct mr_property { const char* name; int property, type, writable; } mr_property;
static const mr_property properties[] = {
    { "CustomTypeName", P_CUSTOM_NAME, T_TEXT, 1 },
    { "ID", P_ID, T_INTEGER, 1 }, { "Description", P_DESCRIPTION, T_TEXT, 1 },
    { "Address", P_ADDRESS, T_TEXT, 1 }, { "CurrentAddress", P_CURRENT, T_INTEGER, 0 },
    { "Type", P_TYPE, T_INTEGER, 1 }, { "Value", P_VALUE, T_TEXT, 1 }, { "Active", P_ACTIVE, T_BOOLEAN, 1 },
    { "OffsetCount", P_OFFSETS, T_INTEGER, 1 }, { "Count", P_COUNT, T_INTEGER, 0 },
    { "Parent", P_PARENT, T_RECORD, 1 }, { "ShowAsHex", P_HEX, T_BOOLEAN, 1 }, { "ShowAsSigned", P_SIGNED, T_BOOLEAN, 1 },
    { "IsGroupHeader", P_GROUP, T_BOOLEAN, 1 }, { "IsAddressGroupHeader", P_ADDRESS_GROUP, T_BOOLEAN, 1 },
    { "Script", P_SCRIPT, T_TEXT, 1 }, { "AllowIncrease", P_INCREASE, T_BOOLEAN, 1 },
    { "AllowDecrease", P_DECREASE, T_BOOLEAN, 1 }, { "Color", P_COLOR, T_INTEGER, 1 }, { "Selected", P_SELECTED, T_BOOLEAN, 0 }, { NULL, 0, 0, 0 }
};
static int64_t mr_call(lua_State* L, int op, int64_t id, int64_t argument, int64_t second,
    const char* input, int input_size, void* output, int capacity) {
    dd_lua* host = dd_host(L); char error[2048] = { 0 }; int64_t result = 0;
    if (!host->records) return luaL_error(L, "No address list is bound to this Lua state.");
    int success = host->records(host->user, op, id, argument, second, input, input_size, output, capacity, &result, error, sizeof(error));
    if (host->aborted) return luaL_error(L, "%s", host->abort_reason);
    if (!success) return luaL_error(L, "%s", error);
    return result;
}
static void push_mr(lua_State* L, int64_t id, int kind) {
    if (id == 0 && kind == K_RECORD) { lua_pushnil(L); return; }
    mr_object* object = (mr_object*)lua_newuserdatauv(L, sizeof(mr_object), 0);
    object->id = id; object->kind = kind; luaL_setmetatable(L, MR_META);
}
int dd_push_expression_record(lua_State* L, int64_t document_id) {
    if (!dd_host(L)->records || document_id < 0) return 0;
    int64_t id = mr_call(L, R_ID, 0, document_id, 0, NULL, 0, NULL, 0);
    if (!id) return 0;
    push_mr(L, id, K_RECORD); return 1;
}
static const char* mr_text(lua_State* L, int index, size_t* size) {
    const char* text = luaL_checklstring(L, index, size);
    if (*size > MR_TEXT) luaL_error(L, "MemoryRecord text exceeds its size limit.");
    return text;
}
static int64_t mr_lookup(lua_State* L, int argument) {
    if (lua_isnumber(L, argument)) return mr_call(L, R_INDEX, 0, luaL_checkinteger(L, argument), 0, NULL, 0, NULL, 0);
    size_t size; const char* text = mr_text(L, argument, &size);
    return mr_call(L, R_DESCRIPTION, 0, 0, 0, text, (int)size, NULL, 0);
}
static int mr_get(lua_State* L, int64_t id, int property, int type) {
    if (type == T_TEXT) {
        int64_t* ticket = (int64_t*)lua_newuserdatauv(L, sizeof(int64_t), 0); *ticket = 0;
        luaL_setmetatable(L, "Doge.RecordText");
        int size = 0;
        *ticket = mr_call(L, R_TEXT, id, property, 0, NULL, 0, &size, sizeof(size));
        char* bytes = (char*)lua_newuserdatauv(L, size, 0);
        mr_call(L, R_COPY_TEXT, *ticket, 0, 0, NULL, 0, bytes, size); *ticket = 0;
        lua_pushlstring(L, bytes, size); lua_remove(L, -2); lua_remove(L, -2); return 1;
    }
    int64_t value = mr_call(L, R_GET, id, property, 0, NULL, 0, NULL, 0);
    if (type == T_BOOLEAN) lua_pushboolean(L, value != 0);
    else if (type == T_RECORD) push_mr(L, value, K_RECORD);
    else lua_pushinteger(L, value);
    return 1;
}
static void mr_set_address(lua_State* L, int64_t id, int index) {
    if (lua_type(L, index) == LUA_TNUMBER) mr_call(L, R_ADDRESS, id, luaL_checkinteger(L, index), 1, NULL, 0, NULL, 0);
    else { size_t size; const char* text = mr_text(L, index, &size); mr_call(L, R_ADDRESS, id, 0, 0, text, (int)size, NULL, 0); }
}
static void mr_set(lua_State* L, int64_t id, int property, int type, int index) {
    if (property == P_ADDRESS) { mr_set_address(L, id, index); return; }
    if (property == P_PARENT) {
        int64_t parent = 0;
        if (!lua_isnil(L, index)) {
            mr_object* target = (mr_object*)luaL_checkudata(L, index, MR_META);
            luaL_argcheck(L, target->kind == K_RECORD, index, "expected a MemoryRecord"); parent = target->id;
        }
        mr_call(L, R_APPEND, id, parent, 0, NULL, 0, NULL, 0); return;
    }
    if (type == T_TEXT) {
        size_t size; const char* text = mr_text(L, index, &size);
        mr_call(L, R_SET, id, property, 0, text, (int)size, NULL, 0);
    } else mr_call(L, R_SET, id, property, type == T_BOOLEAN ? lua_toboolean(L, index) : luaL_checkinteger(L, index), NULL, 0, NULL, 0);
}
static int get_number(lua_State* L, int64_t id) {
    uint64_t bits = 0;
    int type = (int)mr_call(L, R_NUMBER, id, 0, 0, NULL, 0, &bits, 8);
    if (type == 1) lua_pushinteger(L, (lua_Integer)bits);
    else if (type == 2) { double value; memcpy(&value, &bits, 8); lua_pushnumber(L, value); }
    else lua_pushnil(L);
    return 1;
}
static void set_number(lua_State* L, int64_t id, int index) {
    int64_t bits; int type;
    if (lua_isinteger(L, index)) { bits = lua_tointeger(L, index); type = 1; }
    else { double value = luaL_checknumber(L, index); memcpy(&bits, &value, 8); type = 2; }
    mr_call(L, R_SET_NUMBER, id, type, bits, NULL, 0, NULL, 0);
}
static void set_record_event(lua_State* L, int64_t id, const char* key, int index) {
    luaL_argcheck(L, lua_isnil(L, index) || lua_isfunction(L, index) || lua_isstring(L, index), index, "expected function, name or nil");
    mr_call(L, R_GET, id, P_ID, 0, NULL, 0, NULL, 0);
    lua_getfield(L, LUA_REGISTRYINDEX, "dd.recordEvents"); lua_rawgeti(L, -1, id);
    if (!lua_istable(L, -1)) { lua_pop(L, 1); lua_newtable(L); lua_pushvalue(L, -1); lua_rawseti(L, -3, id); }
    lua_pushvalue(L, index); lua_setfield(L, -2, key);
}
static void select_record(lua_State* L, int index) {
    int64_t id = 0;
    if (!lua_isnil(L, index)) {
        mr_object* record = (mr_object*)luaL_checkudata(L, index, MR_META);
        luaL_argcheck(L, record->kind == K_RECORD, index, "expected a MemoryRecord or nil");
        id = record->id;
    }
    mr_call(L, R_SELECT_RECORD, 0, id, 0, NULL, 0, NULL, 0);
}
static int mr_method(lua_State* L) {
    mr_object* bound = (mr_object*)luaL_testudata(L, lua_upvalueindex(1), MR_META);
    mr_object object;
    int method = (int)lua_tointeger(L, lua_upvalueindex(2));
    int property = (int)lua_tointeger(L, lua_upvalueindex(3));
    int type = (int)lua_tointeger(L, lua_upvalueindex(4));
    if (bound) { object = *bound; if (lua_rawequal(L, 1, lua_upvalueindex(1))) lua_remove(L, 1); }
    else { object = *(mr_object*)luaL_checkudata(L, 1, MR_META); lua_remove(L, 1); }
    if (object.kind == K_LIST) {
        if (method == R_SELECT_RECORD) { select_record(L, 1); return 0; }
        if (method == R_SELECTED_RECORD) { push_mr(L, mr_call(L, method, 0, 0, 0, NULL, 0, NULL, 0), K_RECORD); return 1; }
        if (method == M_SELECTED_RECORDS) {
            int64_t* ticket = (int64_t*)lua_newuserdatauv(L, sizeof(int64_t), 0); *ticket = 0;
            luaL_setmetatable(L, "Doge.RecordText");
            int size = 0;
            *ticket = mr_call(L, R_SELECTED_RECORDS, 0, 0, 0, NULL, 0, &size, sizeof(size));
            unsigned char* packed = (unsigned char*)lua_newuserdatauv(L, size, 0);
            mr_call(L, R_COPY_TEXT, *ticket, 0, 0, NULL, 0, packed, size); *ticket = 0;
            if (!size) { lua_pushnil(L); return 1; }
            lua_newtable(L);
            // CE keys by absolute row + 1, leaving holes for unselected rows.
            for (int i = 0; i < size; i += 16) {
                int64_t index, id; memcpy(&index, packed + i, 8); memcpy(&id, packed + i + 8, 8);
                push_mr(L, id, K_RECORD); lua_rawseti(L, -2, index);
            }
            return 1;
        }
        if (method == R_COUNT) { lua_pushinteger(L, mr_call(L, R_COUNT, 0, 0, 0, NULL, 0, NULL, 0)); return 1; }
        int64_t id;
        if (method == R_INDEX) id = mr_lookup(L, 1);
        else if (method == R_DESCRIPTION) { size_t size; const char* text = mr_text(L, 1, &size); id = mr_call(L, method, 0, 0, 0, text, (int)size, NULL, 0); }
        else id = mr_call(L, method, 0, method == R_ID ? luaL_checkinteger(L, 1) : 0, 0, NULL, 0, NULL, 0);
        push_mr(L, id, K_RECORD); return 1;
    }
    luaL_argcheck(L, object.kind == K_RECORD, 1, "expected a MemoryRecord");
    if (method == M_EVENT) { set_record_event(L, object.id, property == 0 ? "OnActivate" : property == 1 ? "OnDeactivate" : "OnDestroy", 1); return 0; }
    if (method == M_GET) return mr_get(L, object.id, property, type);
    if (method == M_SET) { mr_set(L, object.id, property, type, 1); return 0; }
    if (method == M_NUMBER) return get_number(L, object.id);
    if (method == M_SET_NUMBER) { set_number(L, object.id, 1); return 0; }
    if (method == M_GET_ADDRESS || method == M_OLD_ADDRESS) {
        mr_get(L, object.id, method == M_GET_ADDRESS ? P_ADDRESS : P_CURRENT, method == M_GET_ADDRESS ? T_TEXT : T_INTEGER);
        int count = (int)mr_call(L, R_GET, object.id, P_OFFSETS, 0, NULL, 0, NULL, 0);
        if (count == 0) return 1;
        lua_createtable(L, count, 0);
        if (method == M_OLD_ADDRESS) { lua_pushinteger(L, mr_call(L, R_BASE, object.id, 0, 0, NULL, 0, NULL, 0)); lua_rawseti(L, -2, 1); }
        for (int i = 0; i < count; ++i) { lua_pushinteger(L, mr_call(L, R_OFFSET, object.id, i, 0, NULL, 0, NULL, 0)); lua_rawseti(L, -2, i + (method == M_OLD_ADDRESS ? 2 : 1)); }
        return 2;
    }
    if (method == M_SET_ADDRESS || method == M_OLD_SET_ADDRESS) {
        int count = 0; int32_t offsets[128];
        if (method == M_OLD_SET_ADDRESS) {
            count = lua_gettop(L) - 1;
            if (count > 128) return luaL_error(L, "Pointer chain exceeds 128 offsets.");
            for (int i = 0; i < count; ++i) offsets[i] = (int32_t)luaL_checkinteger(L, i + 2);
        }
        else if (!lua_isnoneornil(L, 2)) {
            luaL_checktype(L, 2, LUA_TTABLE);
            size_t size = lua_rawlen(L, 2); if (size > 128) return luaL_error(L, "Pointer chain exceeds 128 offsets.");
            count = (int)size;
            for (int i = 0; i < count; ++i) { lua_rawgeti(L, 2, i + 1); offsets[i] = (int32_t)luaL_checkinteger(L, -1); lua_pop(L, 1); }
        }
        mr_set_address(L, object.id, 1);
        mr_call(L, R_SET, object.id, P_OFFSETS, count, NULL, 0, NULL, 0);
        for (int i = 0; i < count; ++i) mr_call(L, R_SET_OFFSET, object.id, i, offsets[i], NULL, 0, NULL, 0);
        return 0;
    }
    if (method == R_CHILD) { push_mr(L, mr_call(L, R_CHILD, object.id, luaL_checkinteger(L, 1), 0, NULL, 0, NULL, 0), K_RECORD); return 1; }
    if (method == R_OFFSET) { lua_pushinteger(L, mr_call(L, R_OFFSET, object.id, luaL_checkinteger(L, 1), 0, NULL, 0, NULL, 0)); return 1; }
    if (method == R_SET_OFFSET) { mr_call(L, R_SET_OFFSET, object.id, luaL_checkinteger(L, 1), luaL_checkinteger(L, 2), NULL, 0, NULL, 0); return 0; }
    if (method == R_APPEND) { mr_set(L, object.id, P_PARENT, T_RECORD, 1); return 0; }
    mr_call(L, method, object.id, method == R_FREEZE ? luaL_optinteger(L, 1, 0) : 0, 0, NULL, 0, NULL, 0); return 0;
}
static int push_method(lua_State* L, int method, int property, int type, int bound) {
    if (bound) lua_pushvalue(L, 1); else lua_pushnil(L);
    lua_pushinteger(L, method); lua_pushinteger(L, property); lua_pushinteger(L, type);
    lua_pushcclosure(L, mr_method, 4); return 1;
}
static const mr_property* property_for(const char* key) {
    for (const mr_property* property = properties; property->name; ++property) if (!strcmp(property->name, key)) return property;
    return NULL;
}
static int record_subproperty(int kind, const char* key, int* type) {
    *type = T_INTEGER;
    if (kind == K_STRING) {
        if (!_stricmp(key, "Size")) return P_STRING_SIZE;
        *type = T_BOOLEAN;
        if (!_stricmp(key, "Unicode")) return P_UNICODE;
        if (!_stricmp(key, "Codepage")) return P_CODEPAGE;
    }
    if (kind == K_BINARY) { if (!_stricmp(key, "Size")) return P_BIT_SIZE; if (!_stricmp(key, "Startbit")) return P_BIT_START; }
    if (kind == K_AOB && !_stricmp(key, "Size")) return P_AOB_SIZE;
    return 0;
}
static int mr_index(lua_State* L) {
    mr_object* object = (mr_object*)luaL_checkudata(L, 1, MR_META);
    if (object->kind == K_RECORDS || ((object->kind == K_LIST || object->kind == K_RECORD || object->kind == K_CHILDREN) && lua_type(L, 2) == LUA_TNUMBER)) {
        int64_t id = object->kind == K_LIST || object->kind == K_RECORDS ? mr_lookup(L, 2)
            : mr_call(L, R_CHILD, object->id, luaL_checkinteger(L, 2), 0, NULL, 0, NULL, 0);
        push_mr(L, id, K_RECORD); return 1;
    }
    if (object->kind == K_OFFSETS || object->kind == K_OFFSET_TEXT) {
        int64_t index = luaL_checkinteger(L, 2);
        if (object->kind == K_OFFSETS) { lua_pushinteger(L, mr_call(L, R_OFFSET, object->id, index, 0, NULL, 0, NULL, 0)); return 1; }
        char* buffer = (char*)lua_newuserdatauv(L, 65536, 0);
        int size = (int)mr_call(L, R_OFFSET_TEXT, object->id, index, 0, NULL, 0, buffer, 65536);
        lua_pushlstring(L, buffer, size); return 1;
    }
    const char* key = luaL_checkstring(L, 2);
    if (object->kind >= K_STRING) {
        int type; int property = record_subproperty(object->kind, key, &type);
        if (property) return mr_get(L, object->id, property, type);
    }
    if (object->kind == K_LIST) {
        if (!strcmp(key, "SelectedRecord")) { push_mr(L, mr_call(L, R_SELECTED_RECORD, 0, 0, 0, NULL, 0, NULL, 0), K_RECORD); return 1; }
        if (!strcmp(key, "SelCount")) { lua_pushinteger(L, mr_call(L, R_SELECTION_COUNT, 0, 0, 0, NULL, 0, NULL, 0)); return 1; }
        if (!strcmp(key, "getSelectedRecord")) return push_method(L, R_SELECTED_RECORD, 0, 0, 1);
        if (!strcmp(key, "setSelectedRecord")) return push_method(L, R_SELECT_RECORD, 0, 0, 1);
        if (!strcmp(key, "getSelectedRecords")) return push_method(L, M_SELECTED_RECORDS, 0, 0, 1);
        if (!strcmp(key, "Count")) { lua_pushinteger(L, mr_call(L, R_COUNT, 0, 0, 0, NULL, 0, NULL, 0)); return 1; }
        if (!strcmp(key, "MemoryRecord")) { push_mr(L, 0, K_RECORDS); return 1; }
        const char* names[] = { "getCount", "getMemoryRecord", "getMemoryRecordByDescription", "getMemoryRecordByID", "createMemoryRecord" };
        for (int i = 0; i < 5; ++i) if (!strcmp(key, names[i])) return push_method(L, i + 1, 0, 0, 1);
        push_mr(L, mr_lookup(L, 2), K_RECORD); return 1;
    }
    if (object->kind == K_RECORD) {
        if (!strcmp(key, "isSelected")) return push_method(L, M_GET, P_SELECTED, T_BOOLEAN, 1);
        if (!strcmp(key, "OnActivate") || !strcmp(key, "OnDeactivate") || !strcmp(key, "OnDestroy")) {
            lua_getfield(L, LUA_REGISTRYINDEX, "dd.recordEvents"); lua_rawgeti(L, -1, object->id);
            if (lua_istable(L, -1)) lua_getfield(L, -1, key); else lua_pushnil(L);
            return 1;
        }
        const mr_property* property = property_for(key);
        if (property) return mr_get(L, object->id, property->property, property->type);
        if (!strcmp(key, "NumericalValue")) return get_number(L, object->id);
        const char* proxies[] = { "Child", "Offset", "OffsetText", "String", "Binary", "Aob" };
        for (int i = 0; i < 6; ++i) if (!strcmp(key, proxies[i])) { push_mr(L, object->id, K_CHILDREN + i); return 1; }
        if (!strncmp(key, "get", 3) || !strncmp(key, "set", 3)) {
            property = property_for(key + 3);
            if (property && (!strncmp(key, "get", 3) || property->writable)) {
                int method = key[0] == 'g' ? M_GET : M_SET;
                if (property->property == P_ADDRESS) method = key[0] == 'g' ? M_GET_ADDRESS : M_SET_ADDRESS;
                return push_method(L, method, property->property, property->type, 1);
            }
        }
        const char* names[] = { "getChild", "getOffset", "setOffset", "appendToEntry", "delete", "destroy", "reinterpret", "beginEdit", "endEdit" };
        int operations[] = { R_CHILD, R_OFFSET, R_SET_OFFSET, R_APPEND, R_DELETE, R_DELETE, R_REINTERPRET, R_BEGIN, R_END };
        for (int i = 0; i < 9; ++i) if (!strcmp(key, names[i])) return push_method(L, operations[i], 0, 0, 1);
    }
    lua_pushnil(L); return 1;
}
static int mr_newindex(lua_State* L) {
    mr_object* object = (mr_object*)luaL_checkudata(L, 1, MR_META);
    if (object->kind == K_OFFSETS) { mr_call(L, R_SET_OFFSET, object->id, luaL_checkinteger(L, 2), luaL_checkinteger(L, 3), NULL, 0, NULL, 0); return 0; }
    if (object->kind == K_OFFSET_TEXT) {
        size_t size; const char* text = mr_text(L, 3, &size);
        mr_call(L, R_SET_OFFSET_TEXT, object->id, luaL_checkinteger(L, 2), 0, text, (int)size, NULL, 0); return 0;
    }
    const char* key = luaL_checkstring(L, 2);
    if (object->kind == K_LIST && !strcmp(key, "SelectedRecord")) { select_record(L, 3); return 0; }
    if (object->kind == K_RECORD) {
        if (!strcmp(key, "OnActivate") || !strcmp(key, "OnDeactivate") || !strcmp(key, "OnDestroy")) {
            set_record_event(L, object->id, key, 3); return 0;
        }
        const mr_property* property = property_for(key);
        if (property && property->writable) { mr_set(L, object->id, property->property, property->type, 3); return 0; }
        if (!strcmp(key, "NumericalValue")) { set_number(L, object->id, 3); return 0; }
    }
    if (object->kind >= K_STRING) {
        int type; int property = record_subproperty(object->kind, key, &type);
        if (property) { mr_set(L, object->id, property, type, 3); return 0; }
    }
    return luaL_error(L, "Unknown or read-only MemoryRecord property: %s", key);
}
static int mr_equal(lua_State* L) {
    mr_object* a = (mr_object*)luaL_checkudata(L, 1, MR_META); mr_object* b = (mr_object*)luaL_checkudata(L, 2, MR_META);
    lua_pushboolean(L, a->kind == b->kind && a->id == b->id); return 1;
}
static int get_list(lua_State* L) {
    mr_call(L, R_COUNT, 0, 0, 0, NULL, 0, NULL, 0); push_mr(L, 0, K_LIST); return 1;
}
void dd_initialize_records(lua_State* L) {
    lua_newtable(L); lua_setfield(L, LUA_REGISTRYINDEX, "dd.recordEvents");
    luaL_newmetatable(L, "Doge.RecordText");
    lua_pushcfunction(L, text_release); lua_setfield(L, -2, "__gc"); lua_pop(L, 1);
    luaL_newmetatable(L, MR_META);
    lua_pushcfunction(L, mr_index); lua_setfield(L, -2, "__index");
    lua_pushcfunction(L, mr_newindex); lua_setfield(L, -2, "__newindex");
    lua_pushcfunction(L, mr_equal); lua_setfield(L, -2, "__eq");
    lua_pushliteral(L, "AddressList/MemoryRecord"); lua_setfield(L, -2, "__metatable"); lua_pop(L, 1);
    lua_pushcfunction(L, get_list); lua_setglobal(L, "getAddressList");
    const char* list_names[] = { "addresslist_getCount", "addresslist_getMemoryRecord", "addresslist_getMemoryRecordByDescription", "addresslist_getMemoryRecordByID", "addresslist_createMemoryRecord" };
    for (int i = 0; i < 5; ++i) { push_method(L, i + 1, 0, 0, 0); lua_setglobal(L, list_names[i]); }
    push_method(L, R_SELECTED_RECORD, 0, 0, 0); lua_setglobal(L, "addresslist_getSelectedRecord");
    push_method(L, R_SELECT_RECORD, 0, 0, 0); lua_setglobal(L, "addresslist_setSelectedRecord");
    push_method(L, M_SELECTED_RECORDS, 0, 0, 0); lua_setglobal(L, "addresslist_getSelectedRecords");
    push_method(L, M_GET, P_SELECTED, T_BOOLEAN, 0); lua_setglobal(L, "memoryrecord_isSelected");
    for (const mr_property* p = properties; p->name; ++p) {
        if (p->property == P_ADDRESS) continue; // The legacy address functions use a different return shape.
        lua_pushfstring(L, "memoryrecord_get%s", p->name); const char* name = lua_tostring(L, -1);
        push_method(L, M_GET, p->property, p->type, 0); lua_setglobal(L, name); lua_pop(L, 1);
        if (p->writable) {
            lua_pushfstring(L, "memoryrecord_set%s", p->name); name = lua_tostring(L, -1);
            push_method(L, M_SET, p->property, p->type, 0); lua_setglobal(L, name); lua_pop(L, 1);
        }
    }
    const char* globals[] = { "memoryrecord_delete", "memoryrecord_appendToEntry", "memoryrecord_reinterpretAddress", "memoryrecord_freeze", "memoryrecord_unfreeze" };
    int ops[] = { R_DELETE, R_APPEND, R_REINTERPRET, R_FREEZE, R_UNFREEZE };
    for (int i = 0; i < 5; ++i) { push_method(L, ops[i], 0, 0, 0); lua_setglobal(L, globals[i]); }
    push_method(L, M_OLD_ADDRESS, 0, 0, 0); lua_setglobal(L, "memoryrecord_getAddress");
    push_method(L, M_OLD_SET_ADDRESS, 0, 0, 0); lua_setglobal(L, "memoryrecord_setAddress");
    const char* events[] = { "memoryrecord_onActivate", "memoryrecord_onDeactivate", "memoryrecord_onDestroy" };
    for (int i = 0; i < 3; ++i) { push_method(L, M_EVENT, i, 0, 0); lua_setglobal(L, events[i]); }
    const char* types[] = { "vtByte", "vtWord", "vtDword", "vtQword", "vtSingle", "vtDouble", "vtString", "vtUnicodeString", "vtByteArray", "vtBinary", "vtAll", "vtAutoAssembler", "vtPointer", "vtCustom", "vtGrouped", "vtByteArrays", "vtCodePageString" };
    for (int i = 0; i < 17; ++i) { lua_pushinteger(L, i); lua_setglobal(L, types[i]); }
}
__declspec(dllexport) void __cdecl dd_lua_bind_records(dd_lua* host, dd_file_call callback) { host->records = callback; }
static int forget_record(lua_State* L) {
    int64_t id = lua_tointeger(L, 1);
    lua_getfield(L, LUA_REGISTRYINDEX, "dd.recordEvents");
    lua_pushnil(L); lua_rawseti(L, -2, id); return 0;
}
__declspec(dllexport) void __cdecl dd_lua_forget_record(dd_lua* host, int64_t id) {
    int top = lua_gettop(host->state);
    lua_pushcfunction(host->state, forget_record); lua_pushinteger(host->state, id);
    lua_pcall(host->state, 1, 0, 0); lua_settop(host->state, top);
}

int dd_invoke_record_event(lua_State* L) {
    int64_t id = lua_tointeger(L, 1);
    int active = lua_toboolean(L, 2), before = lua_toboolean(L, 3), current = lua_toboolean(L, 4);
    lua_getglobal(L, before ? "onMemRecPreExecute" : "onMemRecPostExecute");
    if (lua_isfunction(L, -1)) {
        push_mr(L, id, K_RECORD); lua_pushboolean(L, active);
        if (!before) lua_pushboolean(L, active == current);
        lua_call(L, before ? 2 : 3, 0);
    } else lua_pop(L, 1);
    lua_getfield(L, LUA_REGISTRYINDEX, "dd.recordEvents"); lua_rawgeti(L, -1, id);
    if (!lua_istable(L, -1)) { lua_pushboolean(L, 1); return 1; }
    lua_getfield(L, -1, active ? "OnActivate" : "OnDeactivate");
    if (lua_isstring(L, -1)) { const char* name = lua_tostring(L, -1); lua_getglobal(L, name); lua_remove(L, -2); }
    if (!lua_isfunction(L, -1)) { lua_pushboolean(L, 1); return 1; }
    push_mr(L, id, K_RECORD); lua_pushboolean(L, before); lua_pushboolean(L, current);
    lua_call(L, 3, 1);
    if (!before) { lua_pop(L, 1); lua_pushboolean(L, 1); }
    return 1;
}
int dd_invoke_record_destroy(lua_State* L) {
    int64_t id = lua_tointeger(L, 1);
    lua_getfield(L, LUA_REGISTRYINDEX, "dd.recordEvents"); lua_rawgeti(L, -1, id);
    if (!lua_istable(L, -1)) return 0;
    lua_getfield(L, -1, "OnDestroy");
    if (lua_isstring(L, -1)) { const char* name = lua_tostring(L, -1); lua_getglobal(L, name); lua_remove(L, -2); }
    if (!lua_isfunction(L, -1)) return 0;
    push_mr(L, id, K_RECORD); lua_call(L, 1, 0); return 0;
}
