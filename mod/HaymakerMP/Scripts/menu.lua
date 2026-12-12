-- VR multiplayer menu: a panel of the game's own BPW_HmkrButton widgets (each held by a
-- BP_WidgetHolder actor) floating in front of the player. Press buttons by poking them with
-- either hand; clicks from the game's own menu pointer are also accepted (hooked
-- HmkrButtonBase:HandleButtonClicked). Pages: main, browser, host, direct connect, keyboard.
local ue = require("ue")
local net = require("net")
local maps = require("maps")
local items = require("items")
local M = { open = false }

local SCALE = 0.075          -- widget px -> cm (button 400 px wide = 30 cm)
local ROW_H = 7.5            -- cm between rows
local pool = {}              -- { holder, widget, text, color, visible, x, y, w, h, onClick }
local used = 0
local frame = nil            -- { o, r, u, f } panel basis (world)
local page = "main"
local pageArg = nil
local selected = nil         -- selected server address in the browser
local filter = { source = "All", hideFull = false, hideLocked = false, search = "" }
local host = { name = "", max = 4, password = "", vis = 0, pvp = true, ff = true, respawn = 5, mapIdx = 1, chooseMap = true,
               mode = 0, rounds = 3, roundSecs = 120, ai = false }
local VIS = { [0] = "Public", "Friends only", "Private", "LAN only" }
local VIS_HELP = {
    [0] = "Anyone can find it (Steam list + LAN) and join.",
    "Only your Steam friends see it and can join (or people you invite).",
    "Hidden. Join by your Steam invite, server code or direct IP.",
    "Only on your local network (no Steam).",
}
local ROUND_SECS = { 60, 90, 120, 180, 300 }
local friendPage = 1
local lastFriendsAsk = 0
local itemPage = 1
local kb = nil               -- { title, value, secret, done = fn(value) }
local lastPoke = {}          -- [hand] = os.clock()
local wasInside = {}         -- [hand] = button index
local message, messageUntil = nil, 0
local dirty = true

local COL = {
    normal = { R = 0.10, G = 0.10, B = 0.12, A = 0.92 }, accent = { R = 0.75, G = 0.12, B = 0.10, A = 0.95 },
    sel = { R = 0.15, G = 0.45, B = 0.85, A = 0.95 }, bad = { R = 0.45, G = 0.10, B = 0.10, A = 0.9 },
    label = { R = 0, G = 0, B = 0, A = 0.55 }, ok = { R = 0.12, G = 0.55, B = 0.22, A = 0.95 },
}

function M.toast(msg, seconds) message, messageUntil, dirty = msg, os.clock() + (seconds or 4), true end

-- ------------------------------------------------------------------ button pool

local function newButton()
    local holder = ue.spawn(ue.find("/Game/Blueprints/BP_WidgetHolder.BP_WidgetHolder_C"), ue.vec(0, 0, -100000))
    if not holder then return nil end
    local wbl = StaticFindObject("/Script/UMG.Default__WidgetBlueprintLibrary")
    local w = wbl:Create(holder, ue.find("/Game/VRGK/Blueprints/Widgets/BPW_HmkrButton.BPW_HmkrButton_C"), ue.pc())
    if not ue.valid(w) then ue.destroy(holder) return nil end
    holder.Widget:SetWidget(w)
    holder.Widget:SetTwoSided(true)
    holder:SetActorScale3D(ue.vec(SCALE, SCALE, SCALE))
    return { holder = holder, widget = w }
end

local function place(b)
    local o, r, u, f = frame.o, frame.r, frame.u, frame.f
    local loc = ue.vec(o.X + r.X * b.x + u.X * b.y, o.Y + r.Y * b.x + u.Y * b.y, o.Z + r.Z * b.x + u.Z * b.y)
    b.holder:K2_SetActorLocationAndRotation(loc, { Pitch = 0, Yaw = frame.yaw, Roll = 0 }, false, {}, true)
end

local function button(text, x, y, w, onClick, color)
    used = used + 1
    local b = pool[used]
    if not b then
        b = newButton()
        if not b then used = used - 1 return end
        pool[used] = b
    end
    b.x, b.y, b.w, b.h, b.onClick = x, y, w, ROW_H - 1, onClick
    local px = math.floor(w / SCALE)
    local key = text .. "|" .. px
    if b.key ~= key then
        b.key = key
        pcall(function() b.widget:SetText(FText(text)) end)
        pcall(function() b.holder.Widget:SetDrawSize({ X = px, Y = math.floor((ROW_H - 1) / SCALE) }) end)
    end
    color = color or (onClick and COL.normal or COL.label)
    if b.color ~= color then b.color = color pcall(function() b.widget:SetBackgroundColor(color) end) end
    if not b.visible then b.visible = true pcall(function() b.holder:SetActorHiddenInGame(false) end) end
    place(b)
end

local function hideUnused()
    for i = used + 1, #pool do
        local b = pool[i]
        if b.visible then
            b.visible = false
            b.onClick = nil
            pcall(function()
                b.holder:SetActorHiddenInGame(true)
                b.holder:K2_SetActorLocation(ue.vec(0, 0, -100000), false, {}, true)
            end)
        end
    end
end

-- Lay out a row of {text, weight, onClick, color} cells across the panel width.
local WIDTH = 64
local function row(y, cells)
    local total = 0
    for _, c in ipairs(cells) do total = total + (c[2] or 1) end
    local gap = 1
    local x = -WIDTH / 2
    for _, c in ipairs(cells) do
        local w = (WIDTH - gap * (#cells - 1)) * (c[2] or 1) / total
        button(c[1], x + w / 2, y, w, c[3], c[4])
        x = x + w + gap
    end
end

-- ------------------------------------------------------------------ pages

local function go(p, arg) page, pageArg, dirty = p, arg, true end

local function openKeyboard(title, value, secret, done)
    kb = { title = title, value = value or "", secret = secret, done = done, back = page }
    go("keyboard")
end

local function stateLine()
    local s = net.state
    if not net.online then return "Starting network…" end
    if s == "host" then return string.format("Hosting \"%s\" (%s%s) — %d/%d players", net.serverName, net.gameMode == 1 and "MMA, " or "",
        VIS[net.visibility] or "?", net.players, net.maxPlayers) end
    if s == "client" then return string.format("In \"%s\" — %d/%d players", net.serverName, net.players, net.maxPlayers) end
    if s == "connecting" then return "Connecting…" end
    return net.status ~= "" and net.status or "Not connected"
end

local function visibleServers()
    local out = {}
    for _, s in ipairs(net.servers) do
        local srcOk = filter.source == "All" or (filter.source == "LAN" and s.source == "Lan") or (filter.source == "Internet" and s.source == "Steam")
            or (filter.source == "Friends" and s.source == "Friends")
        local q = filter.search:lower()
        if srcOk and not (filter.hideFull and s.players >= s.max) and not (filter.hideLocked and s.password)
            and (q == "" or s.name:lower():find(q, 1, true) or s.host:lower():find(q, 1, true)) then
            out[#out + 1] = s
        end
    end
    return out
end

local function joinServer(s, password)
    local viaLobby = s.address:sub(1, 6) == "lobby:"     -- a friend's game: details come from Steam when we get there
    if not s.compatible and not viaLobby then
        M.toast(string.format("Version mismatch: server %s, you have %s. Update both to the same HaymakerMP version.", s.version, MOD_VERSION), 8)
        return
    end
    if not viaLobby and s.players >= s.max then M.toast("Server is full.") return end
    if s.password and not password then
        openKeyboard("Password for " .. s.name, "", true, function(v) joinServer(s, v) end)
        return
    end
    net.send(string.format("JOIN %s %s %s", net.enc(s.address), net.enc(password or ""), net.enc(s.name)))
    M.toast("Joining " .. s.name .. "…")
    go("main")
end

local pages = {}

function pages.main(y)
    row(y, { { "HaymakerMP " .. MOD_VERSION .. "   " .. stateLine(), 1 } }); y = y - ROW_H
    if net.state == "idle" or net.state == "offline" then
        row(y, { { "Create Server", 1, function() go("host") end, COL.accent }, { "Server Browser", 1, function() net.send("REFRESH") go("browser") end, COL.accent } }); y = y - ROW_H
        row(y, { { "Direct Connect", 1, function() go("direct") end }, { "Spawn Items", 1, function() go("items") end }, { "Close", 1, function() M.close() end } })
    else
        local canPick = net.isHost or net.chooseMap
        local m = maps.list[host.mapIdx]
        row(y, { { "Now: " .. maps.label(net.map) .. (canPick and ("   Next: " .. m.label) or "   (host picks the map)"), 2.4 },
                 { "<", 0.45, canPick and function() host.mapIdx = (host.mapIdx - 2) % #maps.list + 1 dirty = true end or nil },
                 { ">", 0.45, canPick and function() host.mapIdx = host.mapIdx % #maps.list + 1 dirty = true end or nil },
                 { "Go to map", 1.1, canPick and function()
                     net.send("MAPREQ " .. net.enc(maps.list[host.mapIdx].id))
                     M.toast("Switching everyone to " .. maps.list[host.mapIdx].label .. "…", 3)
                 end or nil, canPick and COL.accent or nil } }); y = y - ROW_H
        row(y, { { "Spawn Items", 1, function() go("items") end, COL.accent }, { "Scores", 1, function() go("scores") end },
                 { "Invite Friends", 1, (net.steam and net.visibility ~= 3) and function() friendPage = 1 net.send("FRIENDS") go("friends") end or nil },
                 { net.isHost and "Stop Server" or "Leave Server", 1, function() net.send("LEAVE") end, COL.bad }, { "Close", 1, function() M.close() end } })
        y = y - ROW_H
        local m = net.match
        if net.gameMode == 1 and m then
            local function nm(id) if id == net.localId then return "You" end local sc = net.scores[id] return sc and sc.name or "?" end
            local phase = ({ [0] = "waiting for an opponent", "starting", "fighting", "between rounds", "fight over" })[m.phase] or ""
            local line = m.phase == 0 and ("MMA: " .. phase) or string.format("MMA: %s vs %s   R%d/%d %d:%02d  (%s)   %d-%d",
                nm(m.red), nm(m.blue), m.round, m.rounds, math.floor(m.secs / 60), m.secs % 60, phase, m.redRounds, m.blueRounds)
            local pos = nil
            for i, id in ipairs(m.queue) do if id == net.localId then pos = i end end
            if pos and pos > 2 then line = line .. string.format("   You're #%d in line", pos - 2) end
            row(y, { { line, 1, nil, COL.sel } }); y = y - ROW_H
            if m.phase == 4 and m.result ~= "" then row(y, { { m.result, 1 } }); y = y - ROW_H end
        end
        local hp = net.me and math.floor(net.me.health + 0.5) or 100
        row(y, { { string.format("You   %d HP", hp), 1 } }); y = y - ROW_H
        for _, rp in pairs(net.remotes) do
            row(y, { { string.format("%s   %d HP%s", rp.name, math.floor(rp.health + 0.5), rp.posture == 4 and "  (knocked out)" or ""), 1 } }); y = y - ROW_H
        end
    end
end

-- Sandbox items: the game's own weapons, spawned in front of you and shared with everyone in the server.
function pages.items(y)
    local per = 12
    local pagesN = math.ceil(#items.catalog / per)
    local total, mine = items.count()
    row(y, { { string.format("Spawn Items  (page %d/%d)   %s", itemPage, pagesN,
        (net.state == "host" or net.state == "client") and string.format("shared items: %d, yours: %d", total, mine) or "offline: only you see them"), 1 } }); y = y - ROW_H
    local first = (itemPage - 1) * per + 1
    for r = 0, 3 do
        local cells = {}
        for c = 0, 2 do
            local i = first + r * 3 + c
            local it = items.catalog[i]
            if it then cells[#cells + 1] = { it[1], 1, function()
                if items.spawnLocal(i) then M.toast(it[1] .. " spawned", 1.5) else M.toast("Couldn't spawn " .. it[1], 3) end
            end } end
        end
        if #cells > 0 then row(y, cells) y = y - ROW_H end
    end
    row(y, { { "< Prev", 1, function() itemPage = (itemPage - 2) % pagesN + 1 dirty = true end },
             { "Next >", 1, function() itemPage = itemPage % pagesN + 1 dirty = true end },
             { "Clear my items", 1.2, function() M.toast(items.clearMine() .. " items removed", 2) end, COL.bad },
             { "Back", 1, function() go("main") end } })
end

function pages.scores(y)
    row(y, { { "Scores  (knock-outs / times knocked out)", 1 } }); y = y - ROW_H
    local list = {}
    local wins = net.match and net.match.wins or {}
    for id, sc in pairs(net.scores) do list[#list + 1] = { id = id, name = sc.name, k = sc.kills, d = sc.deaths, w = wins[id] } end
    table.sort(list, function(a, b) if a.k ~= b.k then return a.k > b.k end return a.d < b.d end)
    for i, e in ipairs(list) do
        local me = e.id == net.localId
        local cells = { { string.format("%d. %s%s", i, e.name, me and " (you)" or ""), 2, nil, me and COL.sel or nil },
                 { "KO " .. e.k, 0.7 }, { "Down " .. e.d, 0.7 } }
        if net.gameMode == 1 then cells[#cells + 1] = { "Fights won " .. (e.w or 0), 1 } end
        row(y, cells); y = y - ROW_H
    end
    row(y, { { "Back", 1, function() go("main") end } })
end

function pages.browser(y)
    local list = visibleServers()
    row(y, { { string.format("Servers (%d)   %s", #list, stateLine()), 1 } }); y = y - ROW_H
    row(y, { { "Name", 2.2 }, { "Host", 1.2 }, { "Players", 0.8 }, { "Ping", 0.6 }, { "Map", 1.1 }, { "Mode", 1 }, { "Lock", 0.5 }, { "Version", 0.9 } }); y = y - ROW_H
    for i = 1, math.min(#list, 6) do
        local s = list[i]
        local pick = function() selected = s.address dirty = true end
        local col = (selected == s.address) and COL.sel or (not s.compatible and COL.bad or COL.normal)
        local viaLobby = s.address:sub(1, 6) == "lobby:"
        if viaLobby and selected ~= s.address then col = COL.normal end
        local name = s.name .. (s.visibility == 1 and " [friends]" or (s.visibility == 2 and " [private]" or ""))
        local hostName = s.friend ~= "" and s.friend ~= s.host and (s.host .. " (" .. s.friend .. ")") or s.host
        row(y, {
            { name, 2.2, pick, col }, { hostName, 1.2, pick, col }, { s.max > 0 and string.format("%d/%d", s.players, s.max) or "?", 0.8, pick, col },
            { s.ping >= 0 and (s.ping .. "ms") or "?", 0.6, pick, col }, { s.map ~= "" and maps.label(s.map) or "?", 1.1, pick, col }, { s.mode ~= "" and s.mode or "?", 1, pick, col },
            { s.password and "Yes" or "-", 0.5, pick, col }, { viaLobby and "?" or (s.compatible and s.version or (s.version .. "!")), 0.9, pick, col },
        })
        y = y - ROW_H
    end
    if #list == 0 then row(y, { { filter.source == "Friends" and "None of your Steam friends are hosting or in a server right now."
        or "No servers found yet. LAN servers appear within seconds; internet list refreshes every 15 s.", 1 } }); y = y - ROW_H end
    row(y, {
        { "Show: " .. filter.source, 1, function() filter.source = ({ All = "Friends", Friends = "Internet", Internet = "LAN", LAN = "All" })[filter.source] dirty = true end },
        { (filter.hideFull and "[x]" or "[ ]") .. " Hide full", 1, function() filter.hideFull = not filter.hideFull dirty = true end },
        { (filter.hideLocked and "[x]" or "[ ]") .. " Hide locked", 1, function() filter.hideLocked = not filter.hideLocked dirty = true end },
    }); y = y - ROW_H
    row(y, {
        { "Join", 1, function()
            for _, s in ipairs(net.servers) do if s.address == selected then joinServer(s) return end end
            M.toast("Select a server first.")
        end, COL.accent },
        { "Refresh", 1, function() net.send("REFRESH") M.toast("Refreshing…", 1.5) end },
        { "Search" .. (filter.search ~= "" and (": " .. filter.search) or ""), 1, function()
            openKeyboard("Search servers", filter.search, false, function(v) filter.search = v end)
        end },
        { "Direct Connect", 1, function() go("direct") end },
        { "Back", 1, function() go("main") end },
    })
end

function pages.host(y)
    row(y, { { "Create Server", 1 } }); y = y - ROW_H
    row(y, { { "Name: " .. (host.name == "" and "(your name)'s server" or host.name), 3, function() openKeyboard("Server name", host.name, false, function(v) if v ~= "" then host.name = v end end) end } }); y = y - ROW_H
    row(y, { { "Max players: " .. host.max, 2 }, { "-", 0.6, function() host.max = math.max(2, host.max - 1) dirty = true end }, { "+", 0.6, function() host.max = math.min(8, host.max + 1) dirty = true end } }); y = y - ROW_H
    row(y, { { "Password: " .. (host.password == "" and "(none)" or string.rep("*", #host.password)), 2, function()
        openKeyboard("Password (empty = none)", host.password, true, function(v) host.password = v end) end },
        { "Clear", 0.6, function() host.password = "" dirty = true end } }); y = y - ROW_H
    row(y, { { "Visibility: " .. VIS[host.vis], 1.2, function() host.vis = (host.vis + 1) % 4 dirty = true end, COL.sel },
        { VIS_HELP[host.vis], 2.6 } }); y = y - ROW_H
    row(y, { { "Mode: " .. (host.mode == 1 and "MMA (rounds, 1 on 1)" or "Sandbox (free fight)"), 1.6, function()
            host.mode = 1 - host.mode
            if host.mode == 1 then for i, m in ipairs(maps.list) do if m.id == "LvOctagon" then host.mapIdx = i end end end
            dirty = true end, COL.sel },
        { "PvP: " .. ((host.pvp or host.mode == 1) and "On" or "Off"), 0.8, host.mode == 0 and function() host.pvp = not host.pvp dirty = true end or nil },
        { "Friendly fire: " .. (host.ff and "On" or "Off"), 1, function() host.ff = not host.ff dirty = true end } }); y = y - ROW_H
    if host.mode == 1 then
        local function nextSecs() for i, v in ipairs(ROUND_SECS) do if v == host.roundSecs then return ROUND_SECS[i % #ROUND_SECS + 1] end end return 120 end
        row(y, { { "Rounds: " .. host.rounds, 0.9, function() host.rounds = ({ [1] = 3, [3] = 5, [5] = 1 })[host.rounds] or 3 dirty = true end },
                 { string.format("Round: %d:%02d", host.roundSecs // 60, host.roundSecs % 60), 0.9, function() host.roundSecs = nextSecs() dirty = true end },
                 { "Game's AI fighters: " .. (host.ai and "On" or "Off"), 1.4, function() host.ai = not host.ai dirty = true end } }); y = y - ROW_H
    end
    if host.mode == 0 then row(y, { { "Respawn: " .. host.respawn .. " s", 2 }, { "-", 0.6, function() host.respawn = math.max(2, host.respawn - 1) dirty = true end },
             { "+", 0.6, function() host.respawn = math.min(30, host.respawn + 1) dirty = true end } }); y = y - ROW_H end
    local m = maps.list[host.mapIdx]
    row(y, { { "Map: " .. m.label, 2 }, { "<", 0.6, function() host.mapIdx = (host.mapIdx - 2) % #maps.list + 1 dirty = true end },
             { ">", 0.6, function() host.mapIdx = host.mapIdx % #maps.list + 1 dirty = true end },
             { "Players pick map: " .. (host.chooseMap and "On" or "Off"), 1.6, function() host.chooseMap = not host.chooseMap dirty = true end } }); y = y - ROW_H
    row(y, { { "Start Hosting", 1, function()
        if (host.vis == 1 or host.vis == 2) and not net.steam then M.toast("Friends only and Private need Steam. Pick Public or LAN only.", 6) return end
        -- HOST name max password visibility pvp ff map respawn port chooseMap mode rounds roundSecs ai
        net.send(string.format("HOST %s %d %s %d %s %s %s %d 0 %s %d %d %d %s", net.enc(host.name), host.max, net.enc(host.password), host.vis,
            (host.pvp or host.mode == 1) and "1" or "0", host.ff and "1" or "0", net.enc(maps.list[host.mapIdx].id), host.respawn,
            host.chooseMap and "1" or "0", host.mode, host.rounds, host.roundSecs, host.ai and "1" or "0"))
        go("main")
    end, COL.accent }, { "Back", 1, function() go("main") end } })
end

-- Steam friends: invite them to your server (a Steam invite they accept from the overlay or chat).
function pages.friends(y)
    if os.clock() - lastFriendsAsk > 5 then lastFriendsAsk = os.clock() net.send("FRIENDS") end
    local list = net.friends or {}
    local per = 8
    local pagesN = math.max(1, math.ceil(#list / per))
    friendPage = math.min(friendPage, pagesN)
    local canInvite = net.isHost and net.visibility ~= 3
    row(y, { { string.format("Steam friends (%d)  page %d/%d   %s", #list, friendPage, pagesN,
        canInvite and "Invite sends a Steam invite; they accept it in Steam while Haymaker is running."
        or "Only the host can invite. Tell the host to invite your friends."), 1 } }); y = y - ROW_H
    if net.friends == nil then row(y, { { "Loading friends from Steam…", 1 } }); y = y - ROW_H end
    for i = (friendPage - 1) * per + 1, math.min(#list, friendPage * per) do
        local f = list[i]
        local status = f.inGame and "In Haymaker" or (f.online and "Online" or "Offline")
        row(y, { { f.name, 2, nil, f.inGame and COL.ok or nil }, { status, 1 },
                 { "Invite", 0.8, canInvite and function() net.send("INVITE " .. f.id) M.toast("Inviting " .. f.name .. "…", 2) end or nil, canInvite and COL.accent or nil } })
        y = y - ROW_H
    end
    row(y, { { "< Prev", 1, function() friendPage = math.max(1, friendPage - 1) dirty = true end },
             { "Next >", 1, function() friendPage = math.min(pagesN, friendPage + 1) dirty = true end },
             { "Back", 1, function() go("main") end } })
end

local directAddr = ""
function pages.direct(y)
    row(y, { { "Direct Connect (IP:port, default port 27778, or steam:<SteamID64>)", 1 } }); y = y - ROW_H
    row(y, { { "Address: " .. (directAddr == "" and "(tap to type)" or directAddr), 1, function()
        openKeyboard("Host address", directAddr, false, function(v) directAddr = v end) end } }); y = y - ROW_H
    row(y, { { "Connect", 1, function()
        if directAddr == "" then M.toast("Type an address first.") return end
        local a = directAddr
        if not a:find(":") then a = a .. ":27778" end
        openKeyboard("Password (leave empty if none)", "", true, function(v)
            net.send(string.format("JOIN %s %s %%", net.enc(a), net.enc(v)))
            M.toast("Connecting to " .. a .. "…")
            page = "main"
        end)
    end, COL.accent }, { "Back", 1, function() go("main") end } })
end

local KEYS = { "1234567890", "QWERTYUIOP", "ASDFGHJKL:", "ZXCVBNM.-_" }
local shift = false
function pages.keyboard(y)
    local shown = kb.secret and string.rep("*", #kb.value) or kb.value
    row(y, { { kb.title .. ":  " .. shown .. "_", 1 } }); y = y - ROW_H
    for _, keys in ipairs(KEYS) do
        local cells = {}
        for ch in keys:gmatch(".") do
            local c = shift and ch or ch:lower()
            cells[#cells + 1] = { c, 1, function() kb.value = kb.value .. c dirty = true end }
        end
        row(y, cells); y = y - ROW_H
    end
    row(y, {
        { shift and "ABC" or "abc", 1, function() shift = not shift dirty = true end },
        { "Space", 2, function() kb.value = kb.value .. " " dirty = true end },
        { "Del", 1, function() kb.value = kb.value:sub(1, -2) dirty = true end },
        { "Cancel", 1, function() go(kb.back) end },
        { "OK", 1.2, function() local k = kb page = k.back dirty = true k.done(k.value) end, COL.accent },
    })
end

-- ------------------------------------------------------------------ open/close/tick

function M.openAt(head, yaw)
    local yr = math.rad(yaw)
    local fx, fy = math.cos(yr), math.sin(yr)
    frame = {
        o = ue.vec(head.X + fx * 55, head.Y + fy * 55, head.Z - 15),
        r = ue.vec(-fy, fx, 0),   -- right as seen by the player
        u = ue.vec(0, 0, 1),
        f = ue.vec(-fx, -fy, 0),  -- panel normal toward the player
        yaw = yaw + 180,
    }
    M.open, dirty = true, true
    page = "main"
end

function M.close()
    M.open = false
    used = 0
    hideUnused()
end

function M.toggle(head, yaw)
    if M.open then M.close() else M.openAt(head, yaw) end
end

local function render()
    used = 0
    local top = 30
    if message and os.clock() < messageUntil then
        row(top + ROW_H, { { message, 1, nil, COL.accent } })
    end
    local fn = pages[page] or pages.main
    local ok, err = pcall(fn, top)
    if not ok then ue.log("menu page " .. page .. " error: " .. tostring(err)) page = "main" end
    hideUnused()
end

local function click(i)
    local b = pool[i]
    if b and b.visible and b.onClick then
        local ok, err = pcall(b.onClick)
        if not ok then ue.log("menu click error: " .. tostring(err)) end
        dirty = true
    end
end

-- Poke detection: fingertip (hand actor) crossing a button plane within its rectangle.
local function poke(handId, p)
    local d = ue.vec(p.X - frame.o.X, p.Y - frame.o.Y, p.Z - frame.o.Z)
    local lx = d.X * frame.r.X + d.Y * frame.r.Y
    local ly = d.Z
    local lz = d.X * frame.f.X + d.Y * frame.f.Y        -- >0 on the player's side
    local inside = nil
    if math.abs(lz) < 5 then
        for i = 1, used do
            local b = pool[i]
            if b.onClick and math.abs(lx - b.x) < b.w / 2 and math.abs(ly - b.y) < b.h / 2 then inside = i break end
        end
    end
    if inside and wasInside[handId] ~= inside and os.clock() - (lastPoke[handId] or 0) > 0.35 then
        lastPoke[handId] = os.clock()
        click(inside)
    end
    wasInside[handId] = inside
end

local lastRender = 0
function M.tick(me)
    if not M.open then return end
    if (page == "browser" or page == "main" or page == "scores" or page == "items" or page == "friends") and os.clock() - lastRender > 1.0 then dirty = true end
    if message and os.clock() > messageUntil then message = nil dirty = true end
    if dirty or os.clock() - lastRender > 2.0 then dirty = false lastRender = os.clock() render() end
    if me then poke(1, me.lhand) poke(2, me.rhand) end
    if page == "browser" then net.send("LIST") end
end

-- Laser-pointer clicks through the game's own button handling.
function M.hookPointer()
    local ok = pcall(RegisterHook, "/Script/Haymaker.HmkrButtonBase:HandleButtonClicked", function(ctx)
        local w = ctx:get()
        for i = 1, used do
            if pool[i].widget == w or (ue.valid(w) and pool[i].widget:GetFullName() == w:GetFullName()) then click(i) return end
        end
    end)
    ue.log("pointer hook " .. (ok and "installed" or "unavailable (poke only)"))
end

function M.setHostMap(id) for i, m in ipairs(maps.list) do if m.id == id then host.mapIdx = i end end end

return M
