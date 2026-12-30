using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;
using Meep2.SDK.Security;
using Meep2.Shared;
using static Meep2.Scripting.Lua.LuaNative;

namespace Meep2.Scripting.Lua;

/// <summary>
/// One Lua state, sandboxed, holding one script compiled, which runs for one message at a time. A script keeps a
/// few of these, one for each message it's running for at once (<see cref="LuaScript"/>).
/// </summary>
/// <remarks>
/// <para>
/// Lua raises errors with <c>longjmp</c>, which mustn't jump over .NET's frames. So nothing here that can raise a Lua
/// error is called from a callback, and callbacks never raise: they return whether they worked, and the Lua
/// wrappers in <c>Sandbox.lua</c> raise the error. Outside a script's run the allocator never refuses memory, so
/// .NET's calls into Lua, which aren't protected, can't fail for want of it.
/// </para>
/// <para>
/// The time limit is kept by the debug library's hook, which runs a Lua function every few thousand instructions,
/// and that asks <see cref="Expired"/>. Raising the timeout from Lua, rather than from a hook in .NET, lets it stop
/// code that can't yield, such as a comparison <c>table.sort</c> is calling.
/// </para>
/// </remarks>
internal sealed unsafe class LuaState : IDisposable
{
    private static readonly byte[] s_sandbox = ReadSandbox();

    // About what a state with the sandbox and a small script holds in native memory, which the collector can't see.
    private const long NativePressure = 256 * 1024;

    private readonly Allowance _allowance;
    private readonly GCHandle _allowanceHandle;
    private readonly GCHandle _self;
    private readonly ScriptSource _source;
    private readonly string? _function;
    private readonly TimeSpan _timeout;
    private readonly MemberReader _reader = new();
    private readonly List<object> _views = [];
    private nint _state;
    private int _chunk, _run, _functions, _viewMeta;
    private long _deadline;
    private bool _expired;

    // What the run in progress is for: the message, the module's context for its checks, what the script holds, and
    // a refusal one of its checks met, which, if the script doesn't catch it, is what the run throws.
    private Message? _message;
    private ModuleContext? _context;
    private Attenuation? _holds;
    private Exception? _denied;

    /// <summary>Makes a state and compiles the script in it.</summary>
    /// <exception cref="ScriptException">The script isn't valid Lua.</exception>
    public LuaState(ScriptSource source, ScriptLimits limits, string? function)
    {
        _source = source;
        _function = function;
        _timeout = limits.Timeout;
        _allowance = new Allowance(limits.Memory);
        _allowanceHandle = GCHandle.Alloc(_allowance);
        _self = GCHandle.Alloc(this, GCHandleType.Weak);
        _state = lua_newstate(&Allocate, GCHandle.ToIntPtr(_allowanceHandle));
        if (_state == 0)
            throw new OutOfMemoryException("Lua couldn't make a state.");
        GC.AddMemoryPressure(NativePressure); // so the collector finalizes states nothing uses before memory runs short
        try
        {
            Open();
            _chunk = Load(Encoding.UTF8.GetBytes(source.Text), source.Name);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    ~LuaState() => Close();

    /// <summary>How many bytes the state holds now.</summary>
    public long MemoryInUse => _allowance.Used;

    /// <summary>Runs the script for a message, or for none, and gives back what it returned.</summary>
    /// <exception cref="ScriptException">It raised an error, ran out of time or memory, or returned something Meep can't use.</exception>
    /// <exception cref="PermissionDeniedException">One of the script's checks refused it, and it didn't catch the refusal.</exception>
    /// <exception cref="NotClearedException">The message is too sensitive for a script that can send it on, or for where it fetched from.</exception>
    public object? Run(Message? message, ModuleContext? context, Attenuation holds, object? extra = null)
    {
        ObjectDisposedException.ThrowIf(_state == 0, this);
        (_message, _context, _holds, _denied) = (message, context, holds, null);
        _reader.For = message;
        lua_settop(_state, 0);
        lua_rawgeti(_state, RegistryIndex, _run);
        lua_rawgeti(_state, RegistryIndex, _chunk);
        if (message is null)
            lua_pushnil(_state);
        else
            PushView(_state, message);
        if (_function is null)
            lua_pushnil(_state);
        else
            PushString(_state, _function);
        Push(_state, extra);
        try
        {
            Call(4);
            return Read(_state, -1, depth: 0);
        }
        finally
        {
            lua_settop(_state, 0);
            _views.Clear();
            _reader.Clear();
            (_message, _context, _holds, _denied) = (null, null, null, null);
        }
    }

    /// <summary>The names of the functions a module's file returns, sorted, by running it once with no message.</summary>
    /// <exception cref="ScriptException">It raised an error, ran out of time or memory, or didn't return a table.</exception>
    public IReadOnlyList<string> Functions()
    {
        lua_settop(_state, 0);
        lua_rawgeti(_state, RegistryIndex, _functions);
        lua_rawgeti(_state, RegistryIndex, _chunk);
        try
        {
            Call(1);
            return Read(_state, -1, depth: 0) is IReadOnlyList<object?> names ? [.. names.OfType<string>()] : [];
        }
        finally
        {
            lua_settop(_state, 0);
        }
    }

    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }

    private void Close()
    {
        if (_state != 0)
        {
            _allowance.Strict = false;
            lua_close(_state);
            _state = 0;
            GC.RemoveMemoryPressure(NativePressure);
        }
        if (_self.IsAllocated)
            _self.Free();
        if (_allowanceHandle.IsAllocated)
            _allowanceHandle.Free();
    }

    // Opens the libraries the sandbox needs, and runs Sandbox.lua with the callbacks it wants.
    private void Open()
    {
        foreach (var library in (string[])["_G", "coroutine", "table", "string", "math", "utf8", "debug"])
        {
            var name = Encoding.UTF8.GetBytes(library + "\0");
            fixed (byte* pointer = name)
                luaL_requiref(_state, pointer, OpenFunction(library == "_G" ? "base" : library), 1);
            Pop(_state, 1);
        }
        var sandbox = Load(s_sandbox, "sandbox");
        lua_rawgeti(_state, RegistryIndex, sandbox);
        PushCallback(&Expired);
        PushCallback(&Index);
        PushCallback(&Length);
        PushCallback(&Next);
        PushCallback(&Text);
        PushCallback(&Equal);
        PushCallback(&NewProxy);
        PushCallback(&Read);
        PushCallback(&Demand);
        PushCallback(&Holds);
        PushCallback(&Exists);
        PushCallback(&List);
        PushCallback(&Stat);
        PushCallback(&Fetch);
        if (lua_pcallk(_state, 14, 3, 0, 0, 0) != Ok)
            throw new InvalidOperationException("Meep's Lua sandbox didn't start: " + ToText(_state, -1));
        _viewMeta = luaL_ref(_state, RegistryIndex);
        _functions = luaL_ref(_state, RegistryIndex);
        _run = luaL_ref(_state, RegistryIndex);
        luaL_unref(_state, RegistryIndex, sandbox);
    }

    private void PushCallback(delegate* unmanaged[Cdecl]<nint, int> callback)
    {
        lua_pushlightuserdata(_state, (void*)GCHandle.ToIntPtr(_self));
        lua_pushcclosure(_state, callback, 1);
    }

    // Compiles Lua text, never bytecode, into a function kept in the registry, and returns its reference.
    private int Load(byte[] text, string name)
    {
        var chunkName = Encoding.UTF8.GetBytes("=" + name + "\0");
        var mode = "t\0"u8;
        int status;
        fixed (byte* buffer = text)
        fixed (byte* namePointer = chunkName)
        fixed (byte* modePointer = mode)
            status = luaL_loadbufferx(_state, buffer, (nuint)text.Length, namePointer, modePointer);
        if (status != Ok)
        {
            var message = ToText(_state, -1) ?? "it isn't Lua";
            Pop(_state, 1);
            var (line, text2) = Located(message);
            throw new ScriptException(ScriptFailure.Syntax, Describe(line, text2), _source, line);
        }
        return luaL_ref(_state, RegistryIndex);
    }

    // Calls the function under the arguments on the stack, within the limits, leaving one result.
    private void Call(int arguments)
    {
        _expired = false;
        _deadline = Stopwatch.GetTimestamp() + (long)(_timeout.TotalSeconds * Stopwatch.Frequency);
        _allowance.Strict = true;
        int status;
        try
        {
            status = lua_pcallk(_state, arguments, 1, 0, 0, 0);
        }
        finally
        {
            _allowance.Strict = false;
            lua_sethook(_state, 0, 0, 0);
        }
        if (status == Ok)
            return;
        if (_expired)
            throw new ScriptException(ScriptFailure.Timeout, $"{_source.Name} ran for longer than its time limit of {Seconds(_timeout)}.", _source);
        if (status == ErrorMemory)
            throw new ScriptException(ScriptFailure.Memory, $"{_source.Name} needed more than its memory limit of {Megabytes(_allowance.Limit)}.", _source);
        var message = lua_type(_state, -1) == TypeString ? ToText(_state, -1)! : "it raised an error that isn't text";
        if (_denied is { } denied && message.EndsWith(denied.Message, StringComparison.Ordinal))
            throw denied; // a refusal the script didn't catch is a refusal, not the script failing
        var (line, text) = Located(message);
        throw new ScriptException(ScriptFailure.Runtime, Describe(line, text), _source, line);
    }

    // The line a Lua message gives for this script, as "Name:12: …", and the rest of it.
    private (int? Line, string Text) Located(string message)
    {
        var prefix = _source.Name + ":";
        if (message.StartsWith(prefix, StringComparison.Ordinal))
        {
            var rest = message.AsSpan(prefix.Length);
            var colon = rest.IndexOf(':');
            if (colon > 0 && int.TryParse(rest[..colon], out var line))
                return (line, rest[(colon + 1)..].TrimStart().ToString());
        }
        return (null, message);
    }

    private string Describe(int? line, string text) => line is { } at ? $"{_source.Where(at)}: {text}" : $"{_source.Name}: {text}";

    private static string Seconds(TimeSpan time) => time.TotalSeconds >= 1 ? $"{time.TotalSeconds:0.###} s" : $"{time.TotalMilliseconds:0} ms";

    private static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024):0.#} MB";

    private static byte[] ReadSandbox()
    {
        using var stream = typeof(LuaState).Assembly.GetManifestResourceStream("Meep2.Scripting.Lua.Sandbox.lua")
            ?? throw new InvalidOperationException("Meep2.Scripting is missing Sandbox.lua.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // ---- Values into Lua ----

    // Pushes a .NET value as Lua sees it: text, numbers, booleans and nothing as themselves, times as text, durations
    // as seconds, and anything with members or items as a read-only view.
    private void Push(nint state, object? value)
    {
        switch (value)
        {
            case null:
                lua_pushnil(state);
                return;
            case bool flag:
                lua_pushboolean(state, flag ? 1 : 0);
                return;
            case string text:
                PushString(state, text);
                return;
            case char c:
                PushString(state, c.ToString());
                return;
            case sbyte or byte or short or ushort or int or uint or long:
                lua_pushinteger(state, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
            case ulong big:
                if (big <= long.MaxValue)
                    lua_pushinteger(state, (long)big);
                else
                    lua_pushnumber(state, big);
                return;
            case float or double:
                lua_pushnumber(state, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
            case decimal number:
                if (number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue)
                    lua_pushinteger(state, (long)number);
                else
                    lua_pushnumber(state, (double)number);
                return;
            case BigInteger integer:
                if (integer >= long.MinValue && integer <= long.MaxValue)
                    lua_pushinteger(state, (long)integer);
                else
                    lua_pushnumber(state, (double)integer);
                return;
            case BigDecimal number:
                lua_pushnumber(state, (double)number);
                return;
            case DateTime time:
                PushString(state, time.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset time:
                PushString(state, time.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                return;
            case TimeSpan span:
                lua_pushnumber(state, span.TotalSeconds);
                return;
            case Guid id:
                PushString(state, id.ToString("D"));
                return;
            case Enum named:
                PushString(state, named.ToString());
                return;
            case byte[] bytes:
                PushBytes(state, bytes);
                return;
            case ReadOnlyMemory<byte> bytes:
                PushBytes(state, bytes.Span);
                return;
            case JsonElement json:
                PushJson(state, json);
                return;
        }
        var type = value.GetType();
        if (MemberReader.IsBlocked(type))
        {
            lua_pushnil(state);
            return;
        }
        if (value is not System.Collections.IEnumerable && (type.Namespace ?? "").StartsWith("System", StringComparison.Ordinal))
        {
            PushString(state, value.ToString() ?? "");
            return;
        }
        PushView(state, value);
    }

    private void PushJson(nint state, JsonElement json)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.String:
                PushString(state, json.GetString()!);
                break;
            case JsonValueKind.Number when json.TryGetInt64(out var integer):
                lua_pushinteger(state, integer);
                break;
            case JsonValueKind.Number:
                lua_pushnumber(state, json.GetDouble());
                break;
            case JsonValueKind.True or JsonValueKind.False:
                lua_pushboolean(state, json.ValueKind == JsonValueKind.True ? 1 : 0);
                break;
            case JsonValueKind.Object or JsonValueKind.Array:
                PushView(state, json);
                break;
            default:
                lua_pushnil(state);
                break;
        }
    }

    // A view is userdata holding where its value is in this run's list, with the sandbox's view metatable.
    private void PushView(nint state, object value)
    {
        _views.Add(value);
        *(int*)lua_newuserdatauv(state, sizeof(int), 0) = _views.Count - 1;
        lua_rawgeti(state, RegistryIndex, _viewMeta);
        lua_setmetatable(state, -2);
    }

    private object? ViewAt(nint state, int index)
    {
        if (lua_type(state, index) != TypeUserData)
            return null;
        var slot = (int*)lua_touserdata(state, index);
        return slot is not null && *slot >= 0 && *slot < _views.Count ? _views[*slot] : null;
    }

    // ---- Values out of Lua ----

    // What a script returned, as .NET values: nothing, booleans, numbers as decimals where they fit, text, lists
    // for sequences, dictionaries with text keys for other tables, and a view's own value for a view.
    private object? Read(nint state, int index, int depth)
    {
        switch (lua_type(state, index))
        {
            case TypeNil or TypeNone:
                return null;
            case TypeBoolean:
                return lua_toboolean(state, index) != 0;
            case TypeNumber:
                if (IsInteger(state, index))
                    return (decimal)ToInteger(state, index);
                var number = ToNumber(state, index);
                // By its shortest text, so 0.1 + 0.2 is 0.3 and 70.7 stays 70.7, as people write them.
                return double.IsFinite(number) && Math.Abs(number) < 7.9e28
                    ? decimal.Parse(number.ToString("R", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)
                    : number;
            case TypeString:
                return ToText(state, index);
            case TypeUserData when ViewAt(state, index) is UnreadableMessage unreadable:
                throw new ScriptException(ScriptFailure.Result, $"{_source.Name} returned a message it can't read. {unreadable.Refused().Message}", _source);
            case TypeUserData when ViewAt(state, index) is { } view:
                return view;
            case TypeTable:
                return ReadTable(state, index, depth);
            case var other:
                throw new ScriptException(ScriptFailure.Result, $"{_source.Name} returned a {TypeName(other)}, which can't go in a message.", _source);
        }
    }

    private object ReadTable(nint state, int index, int depth)
    {
        if (depth >= 64)
            throw new ScriptException(ScriptFailure.Result, $"{_source.Name} returned tables nested more than 64 deep, or a table that holds itself.", _source);
        if (lua_checkstack(state, 4) == 0)
            throw new ScriptException(ScriptFailure.Result, $"{_source.Name} returned more than Meep can read.", _source);
        index = index < 0 ? lua_gettop(state) + index + 1 : index;
        var length = (long)lua_rawlen(state, index);
        var list = new List<object?>();
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        lua_pushnil(state);
        while (lua_next(state, index) != 0)
        {
            var value = Read(state, -1, depth + 1);
            switch (lua_type(state, -2))
            {
                case TypeString:
                    fields[ToText(state, -2)!] = value;
                    break;
                case TypeNumber when IsInteger(state, -2):
                    var key = ToInteger(state, -2);
                    if (key >= 1 && key <= length)
                    {
                        while (list.Count < key)
                            list.Add(null);
                        list[(int)key - 1] = value;
                    }
                    else
                    {
                        fields[key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = value;
                    }
                    break;
                case var keyType:
                    throw new ScriptException(ScriptFailure.Result, $"{_source.Name} returned a table with a {TypeName(keyType)} for a key; only text and whole numbers can be keys in a message.", _source);
            }
            Pop(state, 1);
        }
        if (fields.Count == 0)
            return list;
        for (var i = 0; i < list.Count; i++)
            fields[(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = list[i];
        return fields;
    }

    private static string TypeName(int type) => type switch
    {
        TypeFunction => "function",
        TypeThread => "coroutine",
        TypeUserData or TypeLightUserData => "userdata",
        TypeTable => "table",
        TypeNumber => "number",
        TypeString => "string",
        TypeBoolean => "boolean",
        _ => "nil",
    };

    // ---- Callbacks, from Lua ----

    private static LuaState? From(nint state)
    {
        var pointer = (nint)lua_touserdata(state, UpvalueIndex(1));
        return pointer == 0 ? null : GCHandle.FromIntPtr(pointer).Target as LuaState;
    }

    // Runs a callback's work with the allocator lenient, so pushing its results can't fail for want of memory, and
    // turns any exception into (false, message) for the Lua wrapper to raise.
    private static int Callback(nint state, Func<LuaState, nint, int> work)
    {
        var self = From(state);
        if (self is null)
        {
            lua_pushboolean(state, 0);
            PushString(state, "this script's state has been closed");
            return 2;
        }
        var strict = self._allowance.Strict;
        self._allowance.Strict = false;
        try
        {
            lua_checkstack(state, 8);
            return work(self, state);
        }
        catch (Exception exception)
        {
            if (exception is PermissionDeniedException or NotClearedException)
                self._denied = exception;
            lua_settop(state, 0);
            lua_pushboolean(state, 0);
            PushString(state, exception.Message);
            return 2;
        }
        finally
        {
            self._allowance.Strict = strict;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Expired(nint state)
    {
        var self = From(state);
        var expired = self is null || Stopwatch.GetTimestamp() > self._deadline;
        if (expired && self is not null)
            self._expired = true;
        lua_pushboolean(state, expired ? 1 : 0);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Index(nint state) => Callback(state, static (self, L) =>
    {
        var target = self.ViewAt(L, 1) ?? throw new InvalidOperationException("only a message's view can be read this way");
        object? key = lua_type(L, 2) switch
        {
            TypeString => ToText(L, 2),
            TypeNumber when IsInteger(L, 2) => ToInteger(L, 2),
            _ => null,
        };
        var found = key is not null && self._reader.TryRead(target, key, out var value) ? value : null;
        lua_pushboolean(L, 1);
        self.Push(L, found);
        return 2;
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Length(nint state) => Callback(state, static (self, L) =>
    {
        var target = self.ViewAt(L, 1);
        var length = target is null ? 0 : self._reader.Length(target);
        lua_pushboolean(L, 1);
        lua_pushinteger(L, length);
        return 2;
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Next(nint state) => Callback(state, static (self, L) =>
    {
        var target = self.ViewAt(L, 1) ?? throw new InvalidOperationException("only a message's view can be iterated this way");
        object? key = lua_type(L, 2) switch
        {
            TypeString => ToText(L, 2),
            TypeNumber when IsInteger(L, 2) => ToInteger(L, 2),
            _ => null,
        };
        lua_pushboolean(L, 1);
        if (!self._reader.TryNext(target, key, out var next))
        {
            lua_pushnil(L);
            return 2;
        }
        self.Push(L, next);
        self.Push(L, self._reader.TryRead(target, next, out var value) ? value : null);
        return 3;
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Text(nint state) => Callback(state, static (self, L) =>
    {
        var text = self.ViewAt(L, 1) switch
        {
            UnreadableMessage unreadable => throw unreadable.Refused(),
            Message message => message.ToText(),
            JsonElement json => json.GetRawText(),
            null => "",
            var other => other.ToString() ?? "",
        };
        lua_pushboolean(L, 1);
        PushString(L, text);
        return 2;
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Equal(nint state) => Callback(state, static (self, L) =>
    {
        var (a, b) = (self.ViewAt(L, 1), self.ViewAt(L, 2));
        lua_pushboolean(L, a is not null && (ReferenceEquals(a, b) || a.Equals(b)) ? 1 : 0);
        return 1;
    });

    // ---- The meep library: what a script does on the machine, each checked against its message and its holds= ----

    private ModuleContext ContextFor(string what) =>
        _context ?? throw new InvalidOperationException($"{what} can only be used while a module runs the script for a message.");

    private Message MessageFor(string what) =>
        _message ?? throw new InvalidOperationException($"{what} can only be used while a module runs the script for a message.");

    private static string TextArgument(nint state, int index, string what) =>
        lua_type(state, index) == TypeString ? ToText(state, index)! : throw new ArgumentException($"{what} needs text, as in {what}(\"…\").");

    // meep.read(path): the file's bytes as a string, if the message may read it and the script's holds= allows it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(nint state) => Callback(state, static (self, L) =>
    {
        var path = Path.GetFullPath(HomeFolder.Expand(TextArgument(L, 1, "meep.read")));
        var context = self.ContextFor("meep.read");
        context.DemandFile(MeepPermissions.FilesRead, self.MessageFor("meep.read"), path, self._holds);
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException($"There's no file {path}.");
        // Read while the allocator is lenient, so it's held to what the script has left here.
        var left = self._allowance.Limit - self._allowance.Used;
        if (file.Length > left)
            throw new InvalidOperationException($"{path} is {Megabytes(file.Length)}, more than the {Megabytes(Math.Max(left, 0))} the script's memory limit leaves.");
        lua_pushboolean(L, 1);
        PushBytes(L, File.ReadAllBytes(path));
        return 2;
    });

    // meep.demand(name): refuses the run unless the message holds the permission, and for Meep's own, the script too.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Demand(nint state) => Callback(state, static (self, L) =>
    {
        var name = TextArgument(L, 1, "meep.demand");
        self.ContextFor("meep.demand").Demand(name, self.MessageFor("meep.demand"), null, self._holds);
        lua_pushboolean(L, 1);
        return 1;
    });

    // meep.holds(name): whether the message holds the permission, and for Meep's own, the script too.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Holds(nint state) => Callback(state, static (self, L) =>
    {
        var name = TextArgument(L, 1, "meep.holds");
        var holds = self.ContextFor("meep.holds").Holds(name, self.MessageFor("meep.holds"), null, self._holds);
        lua_pushboolean(L, 1);
        lua_pushboolean(L, holds ? 1 : 0);
        return 2;
    });

    // A path as Meep's verbs read one: ~ is the home folder, and the rest is from Meep's working folder.
    private static string FullPath(nint state, string what) => Path.GetFullPath(HomeFolder.Expand(TextArgument(state, 1, what)));

    // meep.exists(path): whether there's a file or folder there, if the script may read it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Exists(nint state) => Callback(state, static (self, L) =>
    {
        var path = FullPath(L, "meep.exists");
        self.ContextFor("meep.exists").DemandFile(MeepPermissions.FilesRead, self.MessageFor("meep.exists"), path, self._holds);
        lua_pushboolean(L, 1);
        lua_pushboolean(L, File.Exists(path) || Directory.Exists(path) ? 1 : 0);
        return 2;
    });

    // meep.list(folder): the names in a folder, sorted, a folder's with / after it, if the script may read it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int List(nint state) => Callback(state, static (self, L) =>
    {
        const int Most = 100_000;
        var path = FullPath(L, "meep.list");
        self.ContextFor("meep.list").DemandFile(MeepPermissions.FilesRead, self.MessageFor("meep.list"), path, self._holds);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"There's no folder {path}.");
        var names = new DirectoryInfo(path).EnumerateFileSystemInfos()
            .Select(entry => entry is DirectoryInfo ? entry.Name + "/" : entry.Name)
            .Take(Most + 1)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (names.Count > Most)
            throw new InvalidOperationException($"{path} has more than {Most:N0} things in it, more than meep.list gives.");
        lua_pushboolean(L, 1);
        lua_createtable(L, names.Count, 0);
        for (var i = 0; i < names.Count; i++)
        {
            PushString(L, names[i]);
            lua_rawseti(L, -2, i + 1);
        }
        return 2;
    });

    // meep.stat(path): what's there, without reading it, or nil for nothing: its Path, Size, Modified and IsFolder, named
    // as a FileEvent's are, so Watch's done= takes one (changed.md, Q792).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stat(nint state) => Callback(state, static (self, L) =>
    {
        var path = FullPath(L, "meep.stat");
        self.ContextFor("meep.stat").DemandFile(MeepPermissions.FilesRead, self.MessageFor("meep.stat"), path, self._holds);
        FileSystemInfo there = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        lua_pushboolean(L, 1);
        self.Push(L, !there.Exists ? null : new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Path"] = path,
            ["Size"] = there is FileInfo file ? file.Length : 0L,
            ["Modified"] = new DateTimeOffset(there.LastWriteTimeUtc).ToString("O", System.Globalization.CultureInfo.InvariantCulture), // as a script sees any time, and can return it
            ["IsFolder"] = there is DirectoryInfo,
        });
        return 2;
    });

    // meep.fetch(url): GETs an address, if the message may send there and the script's holds= allows it, following up
    // to five redirects, each checked again. Gives the body and the status. It blocks in .NET, where the time limit's
    // hook can't run, so it has only the time the script has left, and its body only the memory.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Fetch(nint state) => Callback(state, static (self, L) =>
    {
        var text = TextArgument(L, 1, "meep.fetch");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"meep.fetch needs an http:// or https:// address, not {text}.");
        var (body, status) = self.Get(uri);
        lua_pushboolean(L, 1);
        PushBytes(L, body);
        lua_pushinteger(L, status);
        return 3;
    });

    private static readonly Dictionary<NetworkReach, HttpClient> s_clients = new()
    {
        [NetworkReach.Any] = Client(NetworkReach.Any),
        [NetworkReach.Public] = Client(NetworkReach.Public),
        [NetworkReach.Private] = Client(NetworkReach.Private),
    };

    private static HttpClient Client(NetworkReach reach)
    {
        var handler = Reaching.Handler(reach);
        handler.AllowAutoRedirect = false; // each redirect is checked against the permissions before it's followed
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private (byte[] Body, int Status) Get(Uri uri)
    {
        var context = ContextFor("meep.fetch");
        var message = MessageFor("meep.fetch");
        var left = TimeSpan.FromSeconds((double)(_deadline - Stopwatch.GetTimestamp()) / Stopwatch.Frequency);
        using var time = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        try
        {
            for (var hops = 0; ; hops++)
            {
                var reach = context.DemandEndpoint(MeepPermissions.NetworkSend, message, uri.IdnHost, uri.Port, _holds);
                // Meep can't see what of the message the address was made from, so it's taken to have been all of it.
                context.DemandClear(message?.Sensitivity ?? Sensitivity.Unmarked, Exit.To(uri));
                using var response = s_clients[reach].GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, time.Token).GetAwaiter().GetResult();
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (hops >= 5)
                        throw new InvalidOperationException($"{uri} redirected more than five times.");
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    continue;
                }
                return (ReadBody(response, time.Token), (int)response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (time.IsCancellationRequested)
        {
            _expired = true;
            throw new TimeoutException($"{uri} didn't answer in the time the script had left.");
        }
        catch (Exception exception) when (Reaching.Refusal(exception) is { } denied && !ReferenceEquals(denied, exception))
        {
            throw denied; // refused when connecting, by the kind of address the name had
        }
    }

    // A response's body, refused if it's more than the memory the script has left.
    private byte[] ReadBody(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var left = Math.Max(_allowance.Limit - _allowance.Used, 0);
        if (response.Content.Headers.ContentLength > left)
            throw new InvalidOperationException($"The answer is {Megabytes(response.Content.Headers.ContentLength.Value)}, more than the {Megabytes(left)} the script's memory limit leaves.");
        using var stream = response.Content.ReadAsStream(cancellationToken);
        using var body = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            if (body.Length + read > left)
                throw new InvalidOperationException($"The answer is more than the {Megabytes(left)} the script's memory limit leaves.");
            body.Write(buffer, 0, read);
        }
        return body.ToArray();
    }

    // Empty userdata, for the sandbox's libraries, which it gives a metatable.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NewProxy(nint state)
    {
        lua_newuserdatauv(state, 0, 0);
        return 1;
    }

    // ---- Memory ----

    // How much memory a state may hold, and holds. Strict only while a script runs.
    private sealed class Allowance(long limit)
    {
        public long Limit { get; } = limit;

        public long Used;

        public bool Strict;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Allocate(nint userData, nint pointer, nuint oldSize, nuint newSize)
    {
        var allowance = (Allowance)GCHandle.FromIntPtr(userData).Target!;
        var old = pointer == 0 ? 0 : (long)oldSize; // without a pointer, oldSize says what kind of object it's for
        if (newSize == 0)
        {
            NativeMemory.Free((void*)pointer);
            allowance.Used -= old;
            return 0;
        }
        var growth = (long)newSize - old;
        if (growth > 0 && allowance.Strict && allowance.Used + growth > allowance.Limit)
            return 0; // Lua collects garbage and tries again, then raises a memory error
        var moved = NativeMemory.Realloc((void*)pointer, newSize);
        if (moved is null)
            return 0;
        allowance.Used += growth;
        return (nint)moved;
    }
}
