-- Sets up a Lua state to run scripts sandboxed. It runs once, in the host's own environment, which scripts never
-- see; every script runs in a fresh environment that holds only what's listed here (scripts.md, gate 3).
--
-- What .NET passes in: functions that check the time limit and read the message's view. They never raise errors
-- themselves (a Lua error from .NET would jump over .NET's frames), so the wrappers here raise them instead.

local expired, vindex, vlen, vnext, vtostring, veq, newproxy, mread, mdemand, mholds, mexists, mlist, mstat, mfetch = ...

local sethook, setupvalue, setmeta = debug.sethook, debug.setupvalue, debug.setmetatable
local error, next, pairs, ipairs, type, rawget, setmetatable, select = error, next, pairs, ipairs, type, rawget, setmetatable, select
local resume, create, pack, unpack = coroutine.resume, coroutine.create, table.pack, table.unpack

-- How many instructions run between looks at the clock.
local COUNT = 10000

-- Raised when a script runs out of time. Scripts can catch it with pcall, but once time is up every instruction
-- raises it again, so they can't carry on.
local TIMEOUT = setmetatable({}, { __tostring = function() return "the script ran out of time" end, __metatable = false })

local function stop()
    error(TIMEOUT, 0)
end

local function check()
    if expired() then
        sethook(stop, "", 1)
        error(TIMEOUT, 0)
    end
end

-- Coroutines get the same hook as the code that makes them, so a loop inside one is stopped too.
local function hooked(co)
    sethook(co, check, "", COUNT)
    return co
end

local safe_coroutine = {
    create = function(f) return hooked(create(f)) end,
    wrap = function(f)
        local co = hooked(create(f))
        return function(...)
            local results = pack(resume(co, ...))
            if results[1] then
                return unpack(results, 2, results.n)
            end
            error(results[2], 0)
        end
    end,
    resume = coroutine.resume,
    yield = coroutine.yield,
    status = coroutine.status,
    running = coroutine.running,
    isyieldable = coroutine.isyieldable,
    close = coroutine.close,
}

-- Nothing a script can reach may be changed for the next one. string.dump makes bytecode, which nothing here can
-- load, but it's no use to a script either; and the metatable all strings share is hidden.
string.dump = nil
getmetatable("").__metatable = "string"

-- What every run can reach, shared by all of them, so a run costs one small table rather than a copy of it all.
-- The libraries are copied once and reached through userdata, which reads through to the copy and can't be
-- changed, not even with rawset, which only works on tables.
local base = { _VERSION = _VERSION }
for _, name in ipairs({ "assert", "error", "getmetatable", "ipairs", "next", "pairs", "pcall", "rawequal", "rawget",
    "rawlen", "rawset", "select", "setmetatable", "tonumber", "tostring", "type", "xpcall" }) do
    base[name] = _G[name]
end
-- What a script does on the machine, each checked in .NET against its message and its holds= (scripts.md, gate 3).
local meep = {
    read = function(path)
        local ok, value = mread(path)
        if ok then return value end
        error(value, 2)
    end,
    demand = function(name)
        local ok, problem = mdemand(name)
        if not ok then error(problem, 2) end
    end,
    holds = function(name)
        local ok, value = mholds(name)
        if ok then return value end
        error(value, 2)
    end,
    exists = function(path)
        local ok, value = mexists(path)
        if ok then return value end
        error(value, 2)
    end,
    list = function(folder)
        local ok, value = mlist(folder)
        if ok then return value end
        error(value, 2)
    end,
    stat = function(path)
        local ok, value = mstat(path)
        if ok then return value end
        error(value, 2)
    end,
    fetch = function(url)
        local ok, body, status = mfetch(url)
        if ok then return body, status end
        error(body, 2)
    end,
}

for name, library in pairs({ string = string, table = table, math = math, utf8 = utf8, coroutine = safe_coroutine, meep = meep }) do
    local copy = {}
    for k, v in pairs(library) do copy[k] = v end
    local proxy = newproxy()
    setmeta(proxy, {
        __index = copy,
        __newindex = function() error(name .. " can't be changed", 2) end,
        __pairs = function() return next, copy, nil end,
        __tostring = function() return name end,
        __metatable = name,
    })
    base[name] = proxy
end

-- A run's globals: its own table, whose writes stay in it, reading through to the base.
local GLOBALS = { __index = base, __metatable = "globals" }

-- Messages are read through views: userdata whose reading is done by .NET.
local VIEW = {
    __index = function(view, key)
        local ok, value = vindex(view, key)
        if ok then return value end
        error(value, 2)
    end,
    __newindex = function() error("a message can't be changed", 2) end,
    __len = function(view)
        local ok, length = vlen(view)
        if ok then return length end
        error(length, 2)
    end,
    __pairs = function(view)
        return function(_, key)
            local ok, k, v = vnext(view, key)
            if ok then return k, v end
            error(k, 2)
        end, view, nil
    end,
    __tostring = function(view)
        local ok, text = vtostring(view)
        if ok then return text end
        error(text, 2)
    end,
    __eq = function(a, b) return veq(a, b) end,
    __metatable = "message",
}

local function environment(msg, state)
    local env = setmetatable({ msg = msg, state = state }, GLOBALS)
    env._G = env
    return env
end

local function module_of(chunk, msg)
    local m = chunk(msg)
    if type(m) ~= "table" then
        error("this file returns " .. type(m) .. ", not a table of its functions", 0)
    end
    return m
end

-- Runs a script for one message: a chunk whose code is the script, or with a function's name, a module's chunk
-- that returns a table of functions, and then that function (Q346). Each run starts afresh (Q344).
local function run(chunk, msg, name, state)
    setupvalue(chunk, 1, environment(msg, state))
    sethook(check, "", COUNT)
    if name == nil then
        return chunk(msg)
    end
    local f = rawget(module_of(chunk, msg), name)
    if type(f) ~= "function" then
        error("this file has no function called " .. name, 0)
    end
    return f(msg)
end

-- The names of the functions a module's chunk returns, sorted.
local function functions(chunk)
    setupvalue(chunk, 1, environment(nil))
    sethook(check, "", COUNT)
    local names = {}
    for k, v in next, module_of(chunk, nil) do
        if type(k) == "string" and type(v) == "function" then names[#names + 1] = k end
    end
    table.sort(names)
    return names
end

return run, functions, VIEW
