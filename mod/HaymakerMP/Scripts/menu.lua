-- VR multiplayer menu: a panel of the game's own BPW_HmkrButton widgets (each held by a
-- BP_WidgetHolder actor) floating in front of the player's head. Press a button by pushing a hand
-- into it from the front; clicks from the game's own menu laser are also accepted (hooked
-- HmkrButtonBase:HandleButtonClicked). Pages: main, browser, host, direct, map, scores, friends, keyboard.
-- Sandbox items are spawned from the game's own sandbox menu (items.lua shares them); there is no item page here.
local ue = require("ue")
local net = require("net")
local maps = require("maps")
local fighters = require("fighters")
local M = { open = false }

-- ------------------------------------------------------------------ layout constants (cm)
local SCALE = 0.075          -- widget px -> cm (a 100 px tall button is 7.5 cm)
local ROW_H = 8.5            -- cm between row centres
local BTN_H = 7.5            -- button height (cm)
local GAP = 1                -- cm between cells
local PANEL_W = 56           -- normal panel width (cm)
local KB_W = 66              -- keyboard is wider so keys stay pokeable
local DIST = 45              -- panel distance in front of the eyes (within arm's reach)
local DROP = 6               -- panel origin below eye height
local TOP = 10               -- first row centre above the origin (rows go down from here; ~7 rows max)
local FOLLOW = 100           -- re-anchor the panel when the head ends up this far from where it was opened
local FS_MAX, FS_MIN = 28, 14
local CHAR_W = 0.7           -- rough glyph width in px per font-size unit
local LINE_H = 1.65          -- rough line height in px per font-size unit

-- Poking: hand position relative to the panel plane (cm, positive = player's side).
local ARM_DIST = 12          -- hand must come from at least this far in front...
local TOUCH_DIST = 10        -- ...and reach this close (hand origin is behind the fingertips)
local BEHIND_DIST = -12      -- pushes from further behind the panel than this are ignored
local CLICK_GAP = 0.3        -- s between any two clicks (poke + laser double-fire, page changes)
local OPEN_GRACE = 0.6       -- s after opening before pokes count

local COL = {
    normal = { R = 0.16, G = 0.18, B = 0.24, A = 0.95 },
    accent = { R = 0.75, G = 0.12, B = 0.10, A = 0.95 },
    sel    = { R = 0.15, G = 0.45, B = 0.85, A = 0.95 },
    bad    = { R = 0.45, G = 0.10, B = 0.10, A = 0.95 },
    ok     = { R = 0.12, G = 0.55, B = 0.22, A = 0.95 },
    label  = { R = 0.00, G = 0.00, B = 0.00, A = 0.60 },
    toast  = { R = 0.55, G = 0.35, B = 0.05, A = 0.95 },
}

-- ------------------------------------------------------------------ state
local pool = {}              -- { holder, widget, name, key, color, visible, x, y, w, h, onClick, placed }
local used = 0
local frame = nil            -- panel basis (world): { o, r, f, yaw, head, ver }
local frameVer = 0
local panelW = PANEL_W
local page = "main"
local kb = nil               -- { title, value, secret, done = fn(value), back }
local shift = false
local hands = {}             -- [hand] = { armed = bool }
local lastClick = 0
local openedAt = 0
local message, messageUntil = nil, 0
local dirty = true
local lastRender = 0
local lastList = 0
local lastFriendsAsk = 0
local lastErrLog = 0

local VIS = { [0] = "Public", "Friends only", "Private", "LAN only" }
local VIS_HELP = {
    [0] = "Anyone can find and join it",
    "Only your Steam friends",
    "Hidden: invite, code or IP",
    "Local network only",
}
local ROUND_SECS = { 60, 90, 120, 180, 300 }
local RESPAWN = { 3, 5, 8, 10, 15, 30 }
-- ff: no teams yet, always sent as 1
local host = { name = "", max = 4, password = "", vis = 0, pvp = true, ff = true, respawn = 5, mapIdx = 1, chooseMap = true,
               mode = 0, rounds = 3, roundSecs = 120, ai = false }
local browser = { source = "All", page = 1 }
local friendPage = 1
local mapPick = 1
local direct = { addr = "", password = "" }

-- ------------------------------------------------------------------ small helpers
local function int(x) return math.floor((tonumber(x) or 0) + 0.5) end
local function str(x) if x == nil then return "" end return tostring(x) end
local function ulen(s) return utf8.len(s) or #s end
local function cut(s, n)       -- shorten to n characters (UTF-8 safe), with "..."
    if ulen(s) <= n then return s end
    if n <= 3 then return s:sub(1, math.max(n, 0)) end
    local stop = utf8.offset(s, n - 2)
    return (stop and s:sub(1, stop - 1) or s:sub(1, n - 3)) .. "..."
end
local function cycle(list, v)
    for i, x in ipairs(list) do if x == v then return list[i % #list + 1] end end
    return list[1]
end
local function mapIndex(id)
    for i, m in ipairs(maps.list) do if m.id == id then return i end end
    return nil
end
local function mapLabel(id)
    if id == nil or id == "" then return "?" end
    return maps.label(id)
end

function M.toast(msg, seconds)
    message, messageUntil, dirty = str(msg), os.clock() + (seconds or 4), true
end

-- Choose a font size (and a line break if needed) so `text` fits a pxW x pxH button.
local function fit(text, pxW, pxH)
    local availW, availH = pxW - 24, pxH - 10
    local function measure(t)
        local lines, longest = 0, 1
        for line in (t .. "\n"):gmatch("(.-)\n") do lines = lines + 1 longest = math.max(longest, ulen(line)) end
        return math.min(FS_MAX, math.floor(availW / (CHAR_W * longest)), math.floor(availH / (LINE_H * lines))), lines
    end
    local fs, lines = measure(text)
    if fs < 20 and lines == 1 and text:find(" ") then
        -- wrap at the space closest to the middle
        local mid, best = #text / 2, nil
        for i = 1, #text do
            if text:sub(i, i) == " " and (not best or math.abs(i - mid) < math.abs(best - mid)) then best = i end
        end
        if best then
            local t2 = text:sub(1, best - 1) .. "\n" .. text:sub(best + 1)
            local fs2 = measure(t2)
            if fs2 > fs then text, fs, lines = t2, fs2, 2 end
        end
    end
    if fs < FS_MIN then
        local maxChars = math.max(4, math.floor(availW / (CHAR_W * FS_MIN)))
        local out = {}
        for line in (text .. "\n"):gmatch("(.-)\n") do out[#out + 1] = cut(line, maxChars) end
        text, fs = table.concat(out, "\n"), FS_MIN
    end
    return text, fs
end

-- ------------------------------------------------------------------ button pool

local function newButton()
    local b = nil
    local ok, err = pcall(function()
        local holder = ue.spawn(ue.find("/Game/Blueprints/BP_WidgetHolder.BP_WidgetHolder_C"), ue.vec(0, 0, -100000))
        if not holder then return end
        local wbl = StaticFindObject("/Script/UMG.Default__WidgetBlueprintLibrary")
        local w = wbl:Create(holder, ue.find("/Game/VRGK/Blueprints/Widgets/BPW_HmkrButton.BPW_HmkrButton_C"), ue.pc())
        if not ue.valid(w) then ue.destroy(holder) return end
        holder.Widget:SetWidget(w)
        holder.Widget:SetTwoSided(true)
        holder:SetActorScale3D(ue.vec(SCALE, SCALE, SCALE))
        holder:SetActorHiddenInGame(true)
        b = { holder = holder, widget = w, name = w:GetFullName(), visible = false }
    end)
    if not ok then ue.log("menu: button create failed: " .. tostring(err)) end
    return b
end

local function alive(b)
    return b and ue.valid(b.holder) and ue.valid(b.widget)
end

local function place(b)
    if b.placed == frameVer .. ":" .. b.x .. ":" .. b.y then return end
    local o, r = frame.o, frame.r
    local loc = ue.vec(o.X + r.X * b.x, o.Y + r.Y * b.x, o.Z + b.y)
    local ok = pcall(function() b.holder:K2_SetActorLocationAndRotation(loc, { Pitch = 0, Yaw = frame.yaw, Roll = 0 }, false, {}, true) end)
    if ok then b.placed = frameVer .. ":" .. b.x .. ":" .. b.y end
end

local function button(text, x, y, w, onClick, color)
    used = used + 1
    local b = pool[used]
    if not alive(b) then
        -- first use, or the actor/widget was destroyed (world change): build a fresh one
        if b then ue.destroy(b.holder) b.holder, b.widget, b.visible, b.onClick = nil, nil, false, nil end
        local nb = newButton()
        if not nb then used = used - 1 return end   -- can't spawn right now (e.g. loading); retried next render
        pool[used] = nb
        b = nb
    end
    b.x, b.y, b.w, b.h, b.onClick = x, y, w, BTN_H, onClick
    local pxW, pxH = math.floor(w / SCALE), math.floor(BTN_H / SCALE)
    local key = str(text) .. "|" .. pxW
    if b.key ~= key then
        b.key = key
        local shown, fs = fit(str(text), pxW, pxH)
        -- HmkrButtonBase:SetText takes an FText (UMG); TextRenderComponent elsewhere takes plain strings.
        pcall(function() b.widget:SetText(FText(shown)) end)
        if b.fs ~= fs then b.fs = fs pcall(function() b.widget:SetFontSize(fs) end) end
        if b.pxW ~= pxW then b.pxW = pxW pcall(function() b.holder.Widget:SetDrawSize({ X = pxW, Y = pxH }) end) end
    end
    color = color or (onClick and COL.normal or COL.label)
    if b.color ~= color then b.color = color pcall(function() b.widget:SetBackgroundColor(color) end) end
    place(b)
    if not b.visible then b.visible = true pcall(function() b.holder:SetActorHiddenInGame(false) end) end
end

local function hideUnused()
    for i = used + 1, #pool do
        local b = pool[i]
        if b and b.visible then
            b.visible, b.onClick, b.placed = false, nil, nil
            if alive(b) then pcall(function()
                b.holder:SetActorHiddenInGame(true)
                b.holder:K2_SetActorLocation(ue.vec(0, 0, -100000), false, {}, true)
            end) end
        end
    end
end

-- Lay out a row of { text, weight, onClick, color } cells across the panel width.
local function row(y, cells)
    local total = 0
    for _, c in ipairs(cells) do total = total + (c[2] or 1) end
    local x = -panelW / 2
    for _, c in ipairs(cells) do
        local w = (panelW - GAP * (#cells - 1)) * (c[2] or 1) / total
        button(c[1], x + w / 2, y, w, c[3], c[4])
        x = x + w + GAP
    end
    return y - ROW_H
end

local function makeFrame(head, yaw, dist, drop)
    local yr = math.rad(yaw)
    local fx, fy = math.cos(yr), math.sin(yr)
    frameVer = frameVer + 1
    return {
        o = ue.vec(head.X + fx * dist, head.Y + fy * dist, head.Z - drop),
        r = ue.vec(-fy, fx, 0),      -- right as seen by the player
        f = ue.vec(-fx, -fy, 0),     -- panel normal toward the player
        yaw = yaw + 180,
        head = ue.vec(head.X, head.Y, head.Z),
        ver = frameVer,
    }
end

-- ------------------------------------------------------------------ navigation

local function go(p) page, dirty = p, true end

local function openKeyboard(title, value, secret, done)
    kb = { title = title, value = value or "", secret = secret, done = done, back = page }
    shift = false
    go("keyboard")
end

local function inSession() return net.state == "host" or net.state == "client" end

local function stateLine()
    if not net.online then
        return net.status ~= "" and ("Network: " .. net.status) or "Starting network..."
    end
    local s = net.state
    local players = string.format("%d/%d players", int(net.players), int(net.maxPlayers))
    if s == "host" then
        return string.format("Hosting \"%s\"  %s  %s, %s", str(net.serverName), players,
            net.gameMode == 1 and "MMA" or "Sandbox", VIS[net.visibility] or "?")
    end
    if s == "client" then return string.format("In \"%s\"  %s", str(net.serverName), players) end
    if s == "connecting" then return net.status ~= "" and net.status or "Connecting..." end
    return net.status ~= "" and net.status or "Not connected"
end

local function isLobby(s) return str(s.address):sub(1, 6) == "lobby:" end

local function joinServer(s, password)
    if not net.online then M.toast("Network isn't ready yet.") return end
    local viaLobby = isLobby(s)      -- a friend's game: details come from Steam when we get there
    if not s.compatible and not viaLobby then
        M.toast(string.format("Version mismatch: server %s, you have %s. Both need the same HaymakerMP version.",
            str(s.version) ~= "" and str(s.version) or "?", MOD_VERSION), 8)
        return
    end
    if not viaLobby and int(s.max) > 0 and int(s.players) >= int(s.max) then M.toast("Server is full.") return end
    if s.password and password == nil then
        openKeyboard("Password for " .. str(s.name), "", true, function(v) joinServer(s, v) end)
        return
    end
    net.send(string.format("JOIN %s %s %s", net.enc(s.address), net.enc(password or ""), net.enc(s.name)))
    M.toast("Joining " .. str(s.name) .. "...")
    go("main")
end

-- ------------------------------------------------------------------ pages
local pages = {}

function pages.main(y)
    y = row(y, { { "HaymakerMP " .. str(MOD_VERSION) .. "   " .. stateLine(), 1 } })
    if not net.online then
        y = row(y, { { "Close", 1, function() M.close() end } })
        return
    end
    if net.state == "connecting" then
        y = row(y, { { "Cancel", 1, function() net.send("LEAVE") M.toast("Cancelled.", 2) end, COL.bad },
                     { "Close", 1, function() M.close() end } })
        return
    end
    y = row(y, { { "Fighter: " .. fighters.list[fighters.selected].label .. "  >", 1, function()
        fighters.cycle()
        dirty = true
    end, COL.accent } })
    if not inSession() then
        y = row(y, { { "Create Server", 1, function() go("host") end, COL.accent },
                     { "Server Browser", 1, function() net.send("REFRESH") browser.page = 1 go("browser") end, COL.accent } })
        y = row(y, { { "Direct Connect", 1, function() go("direct") end }, { "Close", 1, function() M.close() end } })
        return
    end

    -- In a server.
    local info = "Map: " .. mapLabel(net.map)
    local me = net.me
    if me and me.health then info = info .. "    You: " .. int(me.health) .. " HP" end
    local m = net.match
    if net.gameMode == 1 and m then
        local function nm(id)
            if id == net.localId then return "You" end
            local sc = net.scores[id]
            return sc and sc.name or "?"
        end
        local phase = ({ [0] = "waiting for an opponent", "starting", "fighting", "between rounds", "fight over" })[int(m.phase)] or ""
        if int(m.phase) == 0 then info = info .. "\nMMA: " .. phase
        else
            local secs = int(m.secs)
            info = info .. string.format("\nMMA: %s vs %s  R%d/%d  %d:%02d  %s  (%d-%d)", nm(m.red), nm(m.blue), int(m.round), int(m.rounds),
                secs // 60, secs % 60, phase, int(m.redRounds), int(m.blueRounds))
        end
        local pos = nil
        for i, id in ipairs(m.queue or {}) do if id == net.localId then pos = i end end
        if pos and pos > 2 then info = info .. string.format("  You're #%d in line", pos - 2) end
        if int(m.phase) == 4 and str(m.result) ~= "" then info = info .. "  " .. str(m.result) end
    end
    y = row(y, { { info, 1, nil, (net.gameMode == 1 and m) and COL.sel or nil } })
    y = row(y, { { "Change Map", 1, function() mapPick = mapIndex(net.map) or 1 go("map") end },
                 { "Scores", 1, function() go("scores") end } })
    if net.isHost and net.steam and net.visibility ~= 3 then
        y = row(y, { { "Invite Friends", 1, function() friendPage = 1 lastFriendsAsk = 0 go("friends") end } })
    end
    y = row(y, { { net.isHost and "Stop Server" or "Leave Server", 1, function()
                     net.send("LEAVE") M.toast(net.isHost and "Server stopped." or "Left the server.", 3)
                 end, COL.bad },
                 { "Close", 1, function() M.close() end } })
end

-- Change the session map (host / "players pick map" servers) or suggest one to the host.
function pages.map(y)
    if not inSession() then go("main") return end
    local canPick = net.isHost or net.chooseMap
    y = row(y, { { "Now on: " .. mapLabel(net.map) .. (canPick and "" or "   (the host decides; you can suggest a map)"), 1 } })
    if mapPick < 1 or mapPick > #maps.list then mapPick = 1 end
    local m = maps.list[mapPick]
    y = row(y, { { "<", 0.7, function() mapPick = (mapPick - 2) % #maps.list + 1 dirty = true end },
                 { m.label, 2, nil, COL.sel },
                 { ">", 0.7, function() mapPick = mapPick % #maps.list + 1 dirty = true end } })
    y = row(y, { { canPick and "Go to this map" or "Suggest to host", 1.4, function()
                     net.send("MAPREQ " .. net.enc(m.id))
                     M.toast(canPick and ("Switching everyone to " .. m.label .. "...") or ("Asked the host for " .. m.label .. "."), 3)
                     go("main")
                 end, COL.accent },
                 { "Back", 1, function() go("main") end } })
end

function pages.scores(y)
    y = row(y, { { "Players   (KO = knock-outs, Down = times knocked out)", 1 } })
    local list = {}
    local wins = net.match and net.match.wins or {}
    for id, sc in pairs(net.scores or {}) do
        local hp
        if id == net.localId then hp = net.me and net.me.health
        else local rp = net.remotes[id] hp = rp and rp.health end
        list[#list + 1] = { id = id, name = str(sc.name), k = int(sc.kills), d = int(sc.deaths), w = int(wins[id]), hp = hp,
                            ko = (net.remotes[id] and net.remotes[id].posture == 4) }
    end
    table.sort(list, function(a, b) if a.k ~= b.k then return a.k > b.k end if a.d ~= b.d then return a.d < b.d end return a.id < b.id end)
    if #list == 0 then y = row(y, { { inSession() and "Waiting for player info..." or "Not in a server.", 1 } }) end
    for i = 1, math.min(#list, 8), 2 do
        local cells = {}
        for j = i, math.min(i + 1, #list) do
            local e = list[j]
            local me = e.id == net.localId
            local line2 = string.format("%s   KO %d   Down %d%s", e.hp and (int(e.hp) .. " HP") or "", e.k, e.d,
                net.gameMode == 1 and ("   Wins " .. e.w) or "")
            if e.ko then line2 = line2 .. "   (down)" end
            cells[#cells + 1] = { string.format("%d. %s%s\n%s", j, cut(e.name, 20), me and " (you)" or "", line2), 1, nil, me and COL.sel or nil }
        end
        if #cells == 1 then cells[2] = { "", 1 } end
        y = row(y, cells)
    end
    row(y, { { "Back", 1, function() go("main") end } })
end

local SOURCES = { "All", "Friends", "Internet", "LAN" }
local function visibleServers()
    local out = {}
    for _, s in ipairs(net.servers or {}) do
        local src = s.source
        local ok = browser.source == "All" or (browser.source == "LAN" and src == "Lan")
            or (browser.source == "Internet" and src == "Steam") or (browser.source == "Friends" and src == "Friends")
        if ok then out[#out + 1] = s end
    end
    return out
end

function pages.browser(y)
    if inSession() then go("main") return end
    local list = visibleServers()
    local per = 4
    local pagesN = math.max(1, math.ceil(#list / per))
    browser.page = math.max(1, math.min(browser.page, pagesN))
    y = row(y, { { string.format("Servers: %d%s", #list, pagesN > 1 and string.format("  (page %d/%d)", browser.page, pagesN) or ""), 1.2 },
                 { "Show: " .. browser.source, 1, function() browser.source = cycle(SOURCES, browser.source) browser.page = 1 dirty = true end, COL.sel },
                 { "Refresh", 0.8, function() net.send("REFRESH") M.toast("Refreshing...", 1.5) end } })
    if #list == 0 then
        y = row(y, { { browser.source == "Friends" and "None of your Steam friends are in a HaymakerMP server right now."
            or "No servers found yet. LAN servers appear within seconds; the internet list refreshes every 15 s.", 1 } })
    end
    for i = (browser.page - 1) * per + 1, math.min(#list, browser.page * per) do
        local s = list[i]
        local viaLobby = isLobby(s)
        local tags = {}
        if not viaLobby then tags[#tags + 1] = int(s.max) > 0 and string.format("%d/%d", int(s.players), int(s.max)) or "?" end
        if tonumber(s.ping) and s.ping >= 0 then tags[#tags + 1] = int(s.ping) .. " ms" end
        if str(s.map) ~= "" then tags[#tags + 1] = mapLabel(s.map) end
        if str(s.mode) ~= "" then tags[#tags + 1] = s.mode end
        if s.visibility == 1 then tags[#tags + 1] = "friends" elseif s.visibility == 2 then tags[#tags + 1] = "private" end
        if s.password then tags[#tags + 1] = "password" end
        local who = str(s.host)
        if str(s.friend) ~= "" and s.friend ~= s.host then who = who .. " (friend: " .. s.friend .. ")" end
        if who ~= "" then table.insert(tags, 1, who) end
        local text = cut(str(s.name), 40) .. "\n" .. table.concat(tags, "  |  ")
        local okVer = s.compatible or viaLobby
        local full = not viaLobby and int(s.max) > 0 and int(s.players) >= int(s.max)
        y = row(y, { { text, 4, nil, okVer and nil or COL.bad },
                     { okVer and (full and "Full" or "Join") or ("Needs " .. (str(s.version) ~= "" and s.version or "other version")), 1,
                       function() joinServer(s) end, (okVer and not full) and COL.accent or COL.bad } })
    end
    row(y, { { "< Prev", 1, pagesN > 1 and function() browser.page = (browser.page - 2) % pagesN + 1 dirty = true end or nil },
             { "Next >", 1, pagesN > 1 and function() browser.page = browser.page % pagesN + 1 dirty = true end or nil },
             { "Direct Connect", 1.3, function() go("direct") end },
             { "Back", 1, function() go("main") end } })
end

function pages.host(y)
    if inSession() then go("main") return end
    y = row(y, { { "Create Server  -  tap a setting to change it", 1 } })
    y = row(y, { { "Name: " .. (host.name == "" and "(your name)'s server" or host.name), 1.3, function()
                     openKeyboard("Server name (empty = default)", host.name, false, function(v) host.name = v end) end },
                 { "Password: " .. (host.password == "" and "none" or string.rep("*", #host.password)), 1, function()
                     openKeyboard("Password (empty = none)", host.password, true, function(v) host.password = v end) end } })
    y = row(y, { { "Visibility: " .. VIS[host.vis], 1, function() host.vis = (host.vis + 1) % 4 dirty = true end, COL.sel },
                 { VIS_HELP[host.vis], 1.1 } })
    if host.mode == 1 then
        y = row(y, { { "Mode: MMA (1 on 1 rounds)", 1.3, function() host.mode = 0 dirty = true end, COL.sel },
                     { "Game AI fighters: " .. (host.ai and "On" or "Off"), 1, function() host.ai = not host.ai dirty = true end } })
        y = row(y, { { "Max players: " .. host.max, 1, function() host.max = host.max % 8 + 1 if host.max < 2 then host.max = 2 end dirty = true end },
                     { "Rounds: " .. host.rounds, 1, function() host.rounds = cycle({ 1, 3, 5 }, host.rounds) dirty = true end },
                     { string.format("Round: %d:%02d", host.roundSecs // 60, host.roundSecs % 60), 1, function()
                         host.roundSecs = cycle(ROUND_SECS, host.roundSecs) dirty = true end } })
    else
        y = row(y, { { "Mode: Sandbox (free fight)", 1.3, function()
                         host.mode = 1
                         host.mapIdx = mapIndex("LvOctagon") or host.mapIdx
                         dirty = true end, COL.sel },
                     { "Players can hit each other: " .. (host.pvp and "On" or "Off"), 1, function() host.pvp = not host.pvp dirty = true end } })
        y = row(y, { { "Max players: " .. host.max, 1, function() host.max = host.max % 8 + 1 if host.max < 2 then host.max = 2 end dirty = true end },
                     { "Respawn: " .. host.respawn .. " s", 1, function() host.respawn = cycle(RESPAWN, host.respawn) dirty = true end } })
    end
    if host.mapIdx < 1 or host.mapIdx > #maps.list then host.mapIdx = 1 end
    local m = maps.list[host.mapIdx]
    y = row(y, { { "<", 0.5, function() host.mapIdx = (host.mapIdx - 2) % #maps.list + 1 dirty = true end },
                 { "Map: " .. m.label, 1.4, nil, COL.sel },
                 { ">", 0.5, function() host.mapIdx = host.mapIdx % #maps.list + 1 dirty = true end },
                 { "Players pick map: " .. (host.chooseMap and "On" or "Off"), 1.4, function() host.chooseMap = not host.chooseMap dirty = true end } })
    row(y, { { "Start Hosting", 1.4, function()
                 if not net.online then M.toast("Network isn't ready yet.") return end
                 if (host.vis == 1 or host.vis == 2) and not net.steam then
                     M.toast("Friends only and Private need Steam. Pick Public or LAN only.", 6) return
                 end
                 local pvp = (host.pvp or host.mode == 1) and "1" or "0"
                 -- HOST name max password visibility pvp ff map respawn port chooseMap mode rounds roundSecs ai  (MpService.Host)
                 net.send(string.format("HOST %s %d %s %d %s %s %s %d %d %s %d %d %d %s",
                     net.enc(host.name), host.max, net.enc(host.password), host.vis, pvp, host.ff and "1" or "0",
                     net.enc(m.id), host.respawn, 0, host.chooseMap and "1" or "0", host.mode, host.rounds, host.roundSecs,
                     host.ai and "1" or "0"))
                 M.toast("Starting server...", 3)
                 go("main")
             end, COL.accent },
             { "Back", 1, function() go("main") end } })
end

-- Steam friends: invite them to your server (a Steam invite they accept from the overlay or chat).
function pages.friends(y)
    if not (inSession() and net.isHost) then go("main") return end
    if os.clock() - lastFriendsAsk > 5 then lastFriendsAsk = os.clock() net.send("FRIENDS") end
    local list = net.friends or {}
    local per = 5
    local pagesN = math.max(1, math.ceil(#list / per))
    friendPage = math.max(1, math.min(friendPage, pagesN))
    y = row(y, { { string.format("Invite Steam friends  (page %d/%d)\nThey accept the invite in Steam while Haymaker is running.", friendPage, pagesN), 1 } })
    if net.friends == nil then y = row(y, { { "Loading friends from Steam...", 1 } })
    elseif #list == 0 then y = row(y, { { "No Steam friends found.", 1 } }) end
    for i = (friendPage - 1) * per + 1, math.min(#list, friendPage * per) do
        local f = list[i]
        local status = f.inGame and "In Haymaker" or (f.online and "Online" or "Offline")
        y = row(y, { { str(f.name), 2, nil, f.inGame and COL.ok or nil }, { status, 1 },
                     { "Invite", 1, function() net.send("INVITE " .. f.id) M.toast("Inviting " .. str(f.name) .. "...", 2) end, COL.accent } })
    end
    row(y, { { "< Prev", 1, pagesN > 1 and function() friendPage = (friendPage - 2) % pagesN + 1 dirty = true end or nil },
             { "Next >", 1, pagesN > 1 and function() friendPage = friendPage % pagesN + 1 dirty = true end or nil },
             { "Back", 1, function() go("main") end } })
end

function pages.direct(y)
    if inSession() then go("main") return end
    y = row(y, { { "Direct Connect: IP:port (port 27778 if left out) or steam:<SteamID64>", 1 } })
    y = row(y, { { "Address: " .. (direct.addr == "" and "(tap to type)" or direct.addr), 1, function()
                     openKeyboard("Host address", direct.addr, false, function(v) direct.addr = v end) end } })
    y = row(y, { { "Password: " .. (direct.password == "" and "none (tap to type)" or string.rep("*", #direct.password)), 1, function()
                     openKeyboard("Server password (empty = none)", direct.password, true, function(v) direct.password = v end) end } })
    row(y, { { "Connect", 1.4, function()
                 if not net.online then M.toast("Network isn't ready yet.") return end
                 local a = direct.addr:gsub("^%s+", ""):gsub("%s+$", "")
                 if a == "" then M.toast("Type an address first.") return end
                 if not a:find(":") then a = a .. ":27778" end
                 net.send(string.format("JOIN %s %s %s", net.enc(a), net.enc(direct.password), net.enc("")))
                 M.toast("Connecting to " .. a .. "...", 4)
                 go("main")
             end, COL.accent },
             { "Back", 1, function() go("main") end } })
end

local KEYS = { "1234567890", "qwertyuiop", "asdfghjkl:", "zxcvbnm.-_" }
function pages.keyboard(y)
    if not kb then go("main") return end
    local shown = kb.secret and string.rep("*", ulen(kb.value)) or kb.value
    y = row(y, { { kb.title .. ":  " .. shown .. "_", 1 } })
    for _, keys in ipairs(KEYS) do
        local cells = {}
        for ch in keys:gmatch(".") do
            local c = shift and ch:upper() or ch
            cells[#cells + 1] = { c, 1, function()
                if ulen(kb.value) < 40 then kb.value = kb.value .. c end
                dirty = true
            end }
        end
        y = row(y, cells)
    end
    row(y, {
        { shift and "ABC" or "abc", 1, function() shift = not shift dirty = true end, shift and COL.sel or nil },
        { "Space", 2, function() if ulen(kb.value) < 40 then kb.value = kb.value .. " " end dirty = true end },
        { "Del", 1, function()
            local n = ulen(kb.value)
            kb.value = n > 0 and kb.value:sub(1, (utf8.offset(kb.value, n) or #kb.value) - 1) or ""
            dirty = true end },
        { "Cancel", 1, function() go(kb.back or "main") kb = nil end, COL.bad },
        { "OK", 1.3, function()
            local k = kb
            kb = nil
            go(k.back or "main")
            k.done(k.value)          -- may switch page again (e.g. joining goes to main)
        end, COL.accent },
    })
end

-- ------------------------------------------------------------------ render / click

local function render()
    used = 0
    panelW = (page == "keyboard") and KB_W or PANEL_W
    if message and os.clock() < messageUntil then
        row(TOP + ROW_H, { { message, 1, nil, COL.toast } })
    end
    local fn = pages[page] or pages.main
    local p = page
    local ok, err = pcall(fn, TOP)
    if not ok then
        if os.clock() - lastErrLog > 2 then lastErrLog = os.clock() ue.log("menu page " .. p .. " error: " .. tostring(err)) end
        used = 0
        panelW = PANEL_W
        row(TOP, { { "Menu error (details in UE4SS.log)", 2 }, { "Back", 1, function() kb = nil go("main") end }, { "Close", 1, function() M.close() end } })
    elseif page ~= p then
        dirty = true                 -- the page redirected itself; draw the new one next tick
    end
    hideUnused()
    lastRender = os.clock()
end

local function click(i, via)
    local b = pool[i]
    if not (M.open and b and b.visible and b.onClick) then return end
    if os.clock() - lastClick < CLICK_GAP then return end
    lastClick = os.clock()
    local ok, err = pcall(b.onClick)
    if not ok then ue.log("menu click error (" .. via .. "): " .. tostring(err)) end
    dirty = true
end

-- Poke: a hand coming from in front of the panel and pushing into a button.
local function poke(handId, p)
    if not p then return end
    local h = hands[handId]
    if not h then h = { armed = false } hands[handId] = h end
    local dx, dy, dz = p.X - frame.o.X, p.Y - frame.o.Y, p.Z - frame.o.Z
    local lx = dx * frame.r.X + dy * frame.r.Y
    local ly = dz
    local lz = dx * frame.f.X + dy * frame.f.Y        -- > 0 on the player's side
    if lz > ARM_DIST then h.armed = true return end
    if lz > TOUCH_DIST or lz < BEHIND_DIST then return end
    -- the hand is at the panel surface
    if h.armed and os.clock() - openedAt > OPEN_GRACE then
        for i = 1, used do
            local b = pool[i]
            if b and b.visible and b.onClick and math.abs(lx - b.x) < b.w / 2 and math.abs(ly - b.y) < b.h / 2 then
                click(i, "poke")
                break
            end
        end
    end
    h.armed = false                  -- pull the hand back out before the next press
end

-- ------------------------------------------------------------------ open/close/tick

function M.openAt(head, yaw)
    if not head then return end
    frame = makeFrame(head, tonumber(yaw) or 0, DIST, DROP)
    M.open, dirty = true, true
    openedAt = os.clock()
    hands = {}
    page = "main"
    kb = nil
end

-- Open (or re-anchor) the menu on a given page, in front of `head`/`yaw` (used by gamemenu.lua when the
-- player presses our entry inside the game's own menu). page: main | host | browser | direct | scores | map.
function M.openPage(p, head, yaw)
    if not M.open or not frame then
        if not head then return end
        M.openAt(head, yaw)
    elseif head then
        frame = makeFrame(head, tonumber(yaw) or 0, DIST, DROP)
        hands = {}
        openedAt = os.clock()
    end
    kb = nil
    if p == "browser" then net.send("REFRESH") browser.page = 1 end
    if p == "map" then mapPick = mapIndex(net.map) or 1 end
    page, dirty = p or "main", true
end

function M.close()
    M.open = false
    kb = nil
    used = 0
    hideUnused()
end

function M.toggle(head, yaw)
    if M.open then M.close() else M.openAt(head, yaw) end
end

-- The game's hand laser (BP_PlayerPointer) is normally attached only while the player is next to one of the game's
-- own menus (pawn "Check proximity to menu" timer). While our panel is open make sure the pointers are attached
-- so the trigger also works; poking with a hand works regardless. All pcall-protected, throttled.
local lastPtr, ptrLogged = 0, false
local function ensurePointers()
    if os.clock() - lastPtr < 1.5 then return end
    lastPtr = os.clock()
    pcall(function()
        local pawn = ue.pawn()
        if not pawn then return end
        local has = true
        local ok, v = pcall(function() return pawn["Has pointers"] end)
        if ok and v ~= nil then has = v and true or false end
        if has then return end
        pawn["Attach Detach hand pointers"](pawn, true)
        if not ptrLogged then ptrLogged = true ue.log("menu: attached game hand pointers") end
    end)
end

-- While the menu is closed, toasts float low in front of the player so session messages aren't lost.
local function toastOnly(me)
    used = 0
    if message and me and me.head then
        frame = makeFrame(me.head, tonumber(me.yaw) or 0, 70, 32)
        panelW = 44
        row(0, { { message, 1, nil, COL.toast } })
    end
    hideUnused()
end

local function dynamicPage()
    return page == "main" or page == "browser" or page == "scores" or page == "friends" or page == "map"
end

function M.tick(me)
    if message and os.clock() > messageUntil then message = nil dirty = true end
    if not M.open then
        if message or used > 0 then toastOnly(me) end
        return
    end
    if not frame then M.close() return end
    -- Follow the player after a teleport, respawn or map load so the menu never ends up out of reach.
    if me and me.head then
        local hx, hy, hz = me.head.X - frame.head.X, me.head.Y - frame.head.Y, me.head.Z - frame.head.Z
        if hx * hx + hy * hy + hz * hz > FOLLOW * FOLLOW then
            frame = makeFrame(me.head, tonumber(me.yaw) or 0, DIST, DROP)
            hands = {}
            dirty = true
        end
    end
    if page == "browser" and os.clock() - lastList > 0.5 then lastList = os.clock() net.send("LIST") end
    if dynamicPage() and os.clock() - lastRender > 1.0 then dirty = true end
    if dirty or os.clock() - lastRender > 3.0 then dirty = false render() end
    if me then poke(1, me.lhand) poke(2, me.rhand) end
    ensurePointers()
end

-- Laser-pointer clicks through the game's own button handling.
function M.hookPointer()
    local ok = pcall(RegisterHook, "/Script/Haymaker.HmkrButtonBase:HandleButtonClicked", function(ctx)
        if not M.open or used == 0 then return end
        local ok2, err = pcall(function()
            local w = ctx:get()
            if not ue.valid(w) then return end
            local name = w:GetFullName()
            for i = 1, used do
                local b = pool[i]
                if b and b.name == name then click(i, "pointer") return end
            end
        end)
        if not ok2 then ue.log("menu pointer hook error: " .. tostring(err)) end
    end)
    ue.log("pointer hook " .. (ok and "installed" or "unavailable (poke only)"))
end

-- Preselect a map in Create Server / Change Map (e.g. when a player asks the host for one).
function M.setHostMap(id)
    local i = mapIndex(id)
    if i then host.mapIdx, mapPick = i, i dirty = true end
end

return M
