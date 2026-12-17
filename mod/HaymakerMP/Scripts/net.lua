-- Pipe client for the HaymakerMP sidecar. One request/reply frame per game tick.
-- The sidecar answers from memory (networking runs on its own thread), so the blocking read
-- here costs well under a millisecond and never waits on the network.
local ue = require("ue")
local M = {
    online = false,
    state = "offline", localId = 0, isHost = false, players = 0, maxPlayers = 0,
    map = "", serverName = "", status = "", steam = false,
    remotes = {},   -- id -> { id, name, health, posture, time, pose = {...} }
    me = nil,       -- { health, posture } authoritative from host
    servers = {},   -- browser rows
    scores = {},    -- id -> { name, kills, deaths } for everyone in the session (incl. us)
    chooseMap = false, respawnSeconds = 5,
    gameMode = 0,   -- 0 sandbox, 1 MMA
    visibility = 0, -- 0 public, 1 friends only, 2 private, 3 LAN only
    aiFighters = false,
    match = nil,    -- MMA: { phase, round, rounds, secs, red, blue, redRounds, blueRounds, result, queue = {}, wins = {} }
    friends = nil,  -- Steam friends list (after "FRIENDS"): { { id, name, online, inGame } }
    onObject = nil, -- fn(t) for "O" object-state lines
}

local outQ = {}
local STREAM_CMDS = { P = true, H = true, OS = true, EP = true, ES = true }   -- resent every frame/tick anyway
local handlers = {}
local w, r
local pipeName
local launchedAt = -1e9
local lastTryOpen = 0

function M.on(kind, fn) handlers[kind] = fn end

local function enc(s)
    s = tostring(s or "")
    if s == "" then return "%" end
    return (s:gsub("[^%w%-%._~:/@]", function(c) return string.format("%%%02X", c:byte()) end))
end
local function dec(s)
    if s == "%" then return "" end
    return (s:gsub("%%(%x%x)", function(h) return string.char(tonumber(h, 16)) end))
end
M.enc, M.dec = enc, dec

local function split(line)
    local t = {}
    for tok in line:gmatch("%S+") do t[#t + 1] = tok end
    return t
end

local function nowMs() return os.clock() * 1000 end

local function gameDir()
    -- MOD_DIR = .../Binaries/Win64/ue4ss/Mods/HaymakerMP/
    local d = MOD_DIR:gsub("ue4ss/Mods/HaymakerMP/$", ""):gsub("/", "\\"):gsub("\\+$", "")
    return d
end

local function launch()
    pipeName = string.format("HaymakerMP_%d_%d", os.time(), math.random(100000, 999999))
    local exe = (MOD_DIR .. "sidecar/HaymakerMP.Sidecar.exe"):gsub("/", "\\")
    local cmd = string.format('start "" "%s" --pipe %s --gamedir "%s" --moddir "%s"',
        exe, pipeName, gameDir(), (MOD_DIR:gsub("/", "\\"):gsub("\\+$", "")))
    ue.log("starting sidecar: " .. cmd)
    os.execute(cmd)
    launchedAt = nowMs()
end

local function close()
    if w then pcall(function() w:close() end) end
    if r then pcall(function() r:close() end) end
    w, r = nil, nil
    M.online = false
    M.state = "offline"
    M.remotes, M.scores, M.servers, M.friends = {}, {}, {}, nil
    M.me, M.match, M.isHost, M.steam = nil, nil, false, false
    M.localId, M.players, M.maxPlayers = 0, 0, 0
    M.map, M.serverName, M.status = "", "", "Reconnecting to sidecar..."
    pipeName, outQ = nil, {}
end

local function tryOpen()
    local fw = io.open("\\\\.\\pipe\\" .. pipeName .. "_in", "wb")
    if not fw then return false end
    local fr
    for _ = 1, 50 do
        fr = io.open("\\\\.\\pipe\\" .. pipeName .. "_out", "rb")
        if fr then break end
    end
    if not fr then fw:close() return false end
    fw:setvbuf("full", 65536)
    w, r = fw, fr
    M.online = true
    ue.log("connected to sidecar")
    return true
end

function M.send(line) outQ[#outQ + 1] = line end

local function handleLine(t)
    local k = t[1]
    if k == "S" then
        M.state, M.localId, M.isHost = t[2], tonumber(t[3]), t[4] == "1"
        M.players, M.maxPlayers = tonumber(t[5]), tonumber(t[6])
        M.map, M.serverName, M.status = dec(t[7]), dec(t[8]), dec(t[9])
        M.steam = t[10] == "1"
        M.chooseMap = t[11] == "1"
        M.respawnSeconds = tonumber(t[12]) or 5
        M.gameMode = tonumber(t[13]) or 0
        M.visibility = tonumber(t[14]) or 0
        M.aiFighters = t[15] == "1"
    elseif k == "EN" then
        if M.onEnemy then pcall(M.onEnemy, t) end
    elseif k == "MT" then
        local q, wins = {}, {}
        for id in dec(t[11] or "%"):gmatch("%d+") do q[#q + 1] = tonumber(id) end
        for id, n in dec(t[12] or "%"):gmatch("(%d+):(%d+)") do wins[tonumber(id)] = tonumber(n) end
        M._match = { phase = tonumber(t[2]), round = tonumber(t[3]), rounds = tonumber(t[4]), secs = tonumber(t[5]),
                     red = tonumber(t[6]), blue = tonumber(t[7]), redRounds = tonumber(t[8]), blueRounds = tonumber(t[9]),
                     result = dec(t[10]), queue = q, wins = wins }
    elseif k == "F" then
        if t[2] == "end" then M.friends = M._friends or {} M._friends = nil
        else
            M._friends = M._friends or {}
            M._friends[#M._friends + 1] = { id = t[2], name = dec(t[3]), online = t[4] == "1", inGame = t[5] == "1" }
        end
    elseif k == "R" then
        local id = tonumber(t[2])
        local p = {}
        for i = 7, #t do p[#p + 1] = tonumber(t[i]) end
        M.remotes[id] = { id = id, name = dec(t[3]), health = tonumber(t[4]), posture = tonumber(t[5]),
                          time = tonumber(t[6]), pose = p, seen = true }
    elseif k == "K" then
        M._scores = M._scores or {}
        M._scores[tonumber(t[2])] = { kills = tonumber(t[3]), deaths = tonumber(t[4]), name = dec(t[5]) }
    elseif k == "O" then
        if M.onObject then
            local ok, err = pcall(M.onObject, t)
            if not ok then ue.log("object state error: " .. tostring(err)) end
        end
    elseif k == "M" then
        M.me = { health = tonumber(t[2]), posture = tonumber(t[3]) }
    elseif k == "B" then
        M._list = M._list or {}
        M._list[#M._list + 1] = {
            address = dec(t[2]), name = dec(t[3]), host = dec(t[4]), players = tonumber(t[5]), max = tonumber(t[6]),
            ping = tonumber(t[7]), map = dec(t[8]), mode = dec(t[9]), password = t[10] == "1", version = dec(t[11]),
            compatible = t[12] == "1", source = t[13], visibility = tonumber(t[14]) or 0, friend = dec(t[15] or "%"),
        }
    elseif k == "E" then
        local fn = handlers[t[2]]
        if fn then
            local ok, err = pcall(fn, t)
            if not ok then ue.log("event " .. t[2] .. " handler error: " .. tostring(err)) end
        end
    end
end

-- Exchange one frame. Called once per game tick from the game thread.
function M.tick()
    if not M.online then
        local now = nowMs()
        if not pipeName or now - launchedAt > 20000 then
            local exe = io.open((MOD_DIR .. "sidecar/HaymakerMP.Sidecar.exe"), "rb")
            if exe then exe:close() launch()
            else M.status = "sidecar missing (reinstall HaymakerMP)" return end
        end
        if now - lastTryOpen > 250 then lastTryOpen = now tryOpen() end
        if not M.online then
            -- Per-frame streams are useless once stale; commands (HOST, JOIN, LIST, ...) wait for the sidecar.
            local keep = {}
            for _, l in ipairs(outQ) do
                local cmd = l:match("^(%S+)")
                if not STREAM_CMDS[cmd] then keep[#keep + 1] = l end
            end
            while #keep > 32 do table.remove(keep, 1) end
            outQ = keep
            return
        end
    end
    local payload = table.concat(outQ, "\n")
    local askedList = ("\n" .. payload):find("\nLIST") ~= nil or ("\n" .. payload):find("\nREFRESH") ~= nil
    outQ = {}
    local ok, err = pcall(function()
        if #payload > 0 then assert(w:write(payload, "\n")) end
        assert(w:write(".\n"))
        assert(w:flush())
    end)
    if not ok then ue.log("sidecar pipe write failed: " .. tostring(err)) close() return end

    for _, rp in pairs(M.remotes) do rp.seen = false end
    M._list = nil
    M._scores = nil
    M._match = nil
    while true do
        local line = r:read("l")
        if line == nil then ue.log("sidecar pipe closed") close() return end
        if line == "." then break end
        -- A bad line must not abort the read: the rest of this reply would be read as the next one (pipe desync).
        local ok, err = pcall(handleLine, split(line))
        if not ok then ue.log("bad sidecar line (" .. line:sub(1, 40) .. "): " .. tostring(err)) end
    end
    for id, rp in pairs(M.remotes) do if not rp.seen then M.remotes[id] = nil end end
    if M._list or askedList then M.servers = M._list or {} end
    M.scores = M._scores or {}
    M.match = M._match
end

function M.shutdown() close() end

return M
