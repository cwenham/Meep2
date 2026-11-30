using System.Runtime.InteropServices;
using System.Text;

namespace Meep2.Scripting.Lua;

/// <summary>
/// Lua 5.4's C API, from the native library KeraLua's package carries for each platform (<c>lua54</c>). Called
/// directly rather than through KeraLua's wrapper, so callbacks are unmanaged function pointers, not marshalled
/// delegates, and nothing makes an object for each coroutine.
/// </summary>
/// <remarks>
/// A function here that can raise a Lua error must only be called where an error is caught by Lua itself: inside a
/// protected call, never from a callback .NET is running, since Lua raises errors with <c>longjmp</c>, and jumping
/// over .NET's frames isn't safe. Callbacks return a status for Lua code to raise instead (see <see cref="LuaState"/>).
/// </remarks>
internal static unsafe partial class LuaNative
{
    private const string Library = "lua54";

    public const int RegistryIndex = -1_000_000 - 1000; // LUA_REGISTRYINDEX, from LUAI_MAXSTACK
    public const int MultipleResults = -1; // LUA_MULTRET

    public const int Ok = 0, Yield = 1, ErrorRun = 2, ErrorSyntax = 3, ErrorMemory = 4, ErrorError = 5;

    public const int TypeNone = -1, TypeNil = 0, TypeBoolean = 1, TypeLightUserData = 2, TypeNumber = 3, TypeString = 4,
        TypeTable = 5, TypeFunction = 6, TypeUserData = 7, TypeThread = 8;

    public const int GcCollect = 2, GcCount = 3;

    public static int UpvalueIndex(int i) => RegistryIndex - i;

    [LibraryImport(Library)] public static partial nint lua_newstate(delegate* unmanaged[Cdecl]<nint, nint, nuint, nuint, nint> allocator, nint userData);
    [LibraryImport(Library)] public static partial void lua_close(nint state);
    [LibraryImport(Library)] public static partial int lua_gettop(nint state);
    [LibraryImport(Library)] public static partial void lua_settop(nint state, int index);
    [LibraryImport(Library)] public static partial void lua_pushvalue(nint state, int index);
    [LibraryImport(Library)] public static partial int lua_checkstack(nint state, int extra);
    [LibraryImport(Library)] public static partial int lua_type(nint state, int index);
    [LibraryImport(Library)] public static partial int lua_isinteger(nint state, int index);
    [LibraryImport(Library)] public static partial double lua_tonumberx(nint state, int index, int* isNumber);
    [LibraryImport(Library)] public static partial long lua_tointegerx(nint state, int index, int* isNumber);
    [LibraryImport(Library)] public static partial int lua_toboolean(nint state, int index);
    [LibraryImport(Library)] public static partial byte* lua_tolstring(nint state, int index, nuint* length);
    [LibraryImport(Library)] public static partial nuint lua_rawlen(nint state, int index);
    [LibraryImport(Library)] public static partial void* lua_touserdata(nint state, int index);
    [LibraryImport(Library)] public static partial void* lua_topointer(nint state, int index);
    [LibraryImport(Library)] public static partial void lua_pushnil(nint state);
    [LibraryImport(Library)] public static partial void lua_pushnumber(nint state, double value);
    [LibraryImport(Library)] public static partial void lua_pushinteger(nint state, long value);
    [LibraryImport(Library)] public static partial byte* lua_pushlstring(nint state, byte* text, nuint length);
    [LibraryImport(Library)] public static partial void lua_pushboolean(nint state, int value);
    [LibraryImport(Library)] public static partial void lua_pushlightuserdata(nint state, void* pointer);
    [LibraryImport(Library)] public static partial void lua_pushcclosure(nint state, delegate* unmanaged[Cdecl]<nint, int> function, int upvalues);
    [LibraryImport(Library)] public static partial int lua_rawgeti(nint state, int index, long n);
    [LibraryImport(Library)] public static partial int lua_rawget(nint state, int index);
    [LibraryImport(Library)] public static partial void lua_rawseti(nint state, int index, long n);
    [LibraryImport(Library)] public static partial void lua_createtable(nint state, int arrayItems, int fields);
    [LibraryImport(Library)] public static partial void* lua_newuserdatauv(nint state, nuint size, int userValues);
    [LibraryImport(Library)] public static partial int lua_setmetatable(nint state, int index);
    [LibraryImport(Library)] public static partial int lua_next(nint state, int index);
    [LibraryImport(Library)] public static partial int lua_pcallk(nint state, int arguments, int results, int handler, nint context, nint continuation);
    [LibraryImport(Library)] public static partial int luaL_loadbufferx(nint state, byte* buffer, nuint size, byte* name, byte* mode);
    [LibraryImport(Library)] public static partial int luaL_ref(nint state, int table);
    [LibraryImport(Library)] public static partial void luaL_unref(nint state, int table, int reference);
    [LibraryImport(Library)] public static partial void luaL_requiref(nint state, byte* name, delegate* unmanaged[Cdecl]<nint, int> open, int global);
    [LibraryImport(Library)] public static partial int lua_gc(nint state, int what, int data);
    [LibraryImport(Library)] public static partial void lua_sethook(nint state, nint hook, int mask, int count);

    private static readonly Lazy<nint> s_library = new(() => NativeLibrary.Load(Library, typeof(LuaNative).Assembly, null));

    /// <summary>One of Lua's standard libraries' open functions, as a pointer for <c>luaL_requiref</c>.</summary>
    public static delegate* unmanaged[Cdecl]<nint, int> OpenFunction(string library) =>
        (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(s_library.Value, "luaopen_" + library);

    public static void Pop(nint state, int count) => lua_settop(state, -count - 1);

    public static void PushString(nint state, string text)
    {
        var count = Encoding.UTF8.GetByteCount(text);
        if (count <= 256)
        {
            var bytes = stackalloc byte[count];
            Encoding.UTF8.GetBytes(text, new Span<byte>(bytes, count));
            lua_pushlstring(state, bytes, (nuint)count);
            return;
        }
        var buffer = Encoding.UTF8.GetBytes(text);
        fixed (byte* pointer = buffer)
            lua_pushlstring(state, pointer, (nuint)buffer.Length);
    }

    public static void PushBytes(nint state, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* pointer = bytes)
            lua_pushlstring(state, pointer, (nuint)bytes.Length);
    }

    /// <summary>The string at an index, read as UTF-8, or null if it isn't a string or a number.</summary>
    public static string? ToText(nint state, int index)
    {
        nuint length;
        var text = lua_tolstring(state, index, &length);
        return text is null ? null : Encoding.UTF8.GetString(text, checked((int)length));
    }

    public static bool IsInteger(nint state, int index) => lua_isinteger(state, index) != 0;

    public static long ToInteger(nint state, int index) => lua_tointegerx(state, index, null);

    public static double ToNumber(nint state, int index) => lua_tonumberx(state, index, null);
}
