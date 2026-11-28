# Lua source provenance

Pinned release: Lua 5.4.8. The source archive was downloaded from the official Lua distribution, `https://www.lua.org/ftp/lua-5.4.8.tar.gz`.

SHA-256: `4f18ddae154e793e46eeab727c59ef1c0c0c2b744e7b94219710d76f530629ae`, checked against the official distribution index.

The `src/*.c` and `src/*.h` files are included in `lua/`, except the standalone `lua.c` and `luac.c` programs. The MIT license and copyright notice are retained in `lua/lua.h`; each source file refers to that notice. This copy is compiled locally into the x64 host DLL. It is not injected into the target process.

Local patch: `lgc.c`, `GCTM`, under `LUA_EMBEDDED_FINALIZER_HOOK`, retains instruction-count hooks while running `__gc` finalizers. Upstream disables hooks there, allowing a finalizer to evade the host budget and block `lua_close`. The host owns the hook (no script debug API) and reinstalls it before close. The finalizer error remains inside Lua's protected call. The verification suite includes an infinite-loop finalizer and bounded disposal. All other vendor files remain unchanged.

The native expression interface is an initial integer-accurate CE expression component. It does not yet replace the existing MoonSharp console or claim binary compatibility with Lua 5.3 native extensions used by CE.
