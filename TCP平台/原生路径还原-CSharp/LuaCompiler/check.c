#include <string.h>
#include "lua.h"
#include "lauxlib.h"

static int discard(lua_State *L, const void *data, size_t size, void *context) {
    (void)L; (void)data; (void)size; (void)context;
    return 0;
}

/* Compile source to a prototype and exercise the bytecode writer; never execute it. */
__declspec(dllexport) int check_lua_source(const char *source, size_t length, const char *name,
                                         char *diagnostic, size_t capacity) {
    lua_State *state = luaL_newstate();
    if (!state) return LUA_ERRMEM;
    int result = luaL_loadbufferx(state, source ? source : "", length, name, "t");
    if (result == LUA_OK) {
        result = lua_dump(state, discard, NULL, 0);
    } else if (capacity) {
        size_t size = 0;
        const char *message = lua_tolstring(state, -1, &size);
        size_t count = size < capacity ? size : capacity - 1;
        if (message && count) memcpy(diagnostic, message, count);
        diagnostic[count] = 0;
    }
    lua_close(state);
    return result;
}
