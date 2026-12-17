-- HaymakerMP: player-hosted multiplayer PvP for Haymaker (UE4SS Lua bridge).
-- Game thread work only: read the local VR pose, exchange one frame with the networking sidecar,
-- drive remote avatars, detect strikes, apply authoritative damage, run the VR menu.
MOD_VERSION = "0.4.2"
local src = debug.getinfo(1, "S").source:gsub("^@", ""):gsub("\\", "/")
MOD_DIR = src:match("^(.*/)Scripts/[^/]+$") or "Mods/HaymakerMP/"

local ue = require("ue")
local net = require("net")
local pose = require("pose")
local avatars = require("avatars")
local combat = require("combat")
local menu = require("menu")
local gamemenu = require("gamemenu")
local maps = require("maps")
local items = require("items")
local enemies = require("enemies")
local mma = require("mma")

local function flag(name)
    local f = io.open(MOD_DIR .. name, "r")
    if f then f:close() return true end
    return false
end

ue.log("HaymakerMP " .. MOD_VERSION .. " loaded from " .. MOD_DIR)

-- ------------------------------------------------------------------ session events

local wantMap = nil   -- map the session is on; we load it when it differs from ours
-- What the game's own "Current Level" was when the session map last changed. If the game later moves to a
-- different map than the session's, the player chose it in the game's own menu (our loads only go to wantMap).
local enumAtIntent = nil
local function setWant(map)
    if map ~= wantMap then
        enumAtIntent = maps.currentEnum()
        maps.resetTries()
    end
    wantMap = map
end
local followAt, revertNoticeAt = 0, 0
local sameMapCached, sameMapAt, sameMapFor = false, -1, nil

net.on("HOSTING", function(t)
    ue.log("hosting " .. net.dec(t[3]) .. " on UDP " .. t[4])
    menu.toast("Server started. Friends can find it in the server browser" .. (net.dec(t[5]) ~= "" and " or join steam:" .. net.dec(t[5]) or "") .. ".", 8)
end)
net.on("CONN", function(t)
    local map = net.dec(t[4])
    menu.toast("Joined " .. net.dec(t[3]), 4)
    setWant(map)
    combat.setSpawnPoint(nil)
end)
net.onEnemy = enemies.onPose
net.on("ENEMY", enemies.onAnnounce)
net.on("ENEMYST", enemies.onState)
net.on("ENEMYDEL", enemies.onDestroy)
net.on("EHIT", enemies.onHit)
net.on("MAP", function(t)
    pcall(enemies.reset)
    setWant(net.dec(t[3]))
    items.reset(false)                 -- items belonged to the old map
    combat.setSpawnPoint(nil)
    if combat.knockedOut then combat.respawn() end
    menu.toast("Map: " .. maps.label(wantMap), 3)
end)
net.on("MAPREQ", function(t)
    local who = tonumber(t[3])
    local name = (net.scores[who] and net.scores[who].name) or ("Player " .. who)
    if net.chooseMap then menu.toast(name .. " picked " .. maps.label(net.dec(t[4])), 3)
    else
        pcall(menu.setHostMap, net.dec(t[4]))
        menu.toast(name .. " asks for " .. maps.label(net.dec(t[4])) .. " (menu > Change Map)", 6)
    end
end)
net.on("OBJ", items.onAnnounce)
net.on("OBJDEL", items.onDestroy)
net.onObject = items.onState
combat.onKill = function(text) menu.toast(text, 4) ue.log(text) end
net.on("JOIN", function(t) menu.toast(net.dec(t[4]) .. " joined", 3) end)
net.on("LEFT", function(t)
    -- t[4] is the reason; the name comes from the scoreboard/remotes, which still hold the player during this frame.
    local id = tonumber(t[3])
    local name = (net.scores[id] and net.scores[id].name) or (net.remotes[id] and net.remotes[id].name) or ("Player " .. tostring(id))
    menu.toast(name .. " left", 3)
    avatars.destroy(id)
end)
net.on("REJECT", function(t) menu.toast("Can't join: " .. net.dec(t[3]), 8) avatars.destroyAll() end)
net.on("DISC", function(t)
    menu.toast("Disconnected: " .. net.dec(t[3]), 8)
    avatars.destroyAll()
    items.reset(true)
    pcall(enemies.reset)
    combat.reset()
    setWant(nil)
end)
net.on("DMG", combat.onDamage)
net.on("STATE", combat.onState)
net.on("HITREJ", function(t) ue.log("hit not accepted by host: " .. t[3]) end)
net.on("TP", mma.onTeleport)
net.on("TOAST", function(t) menu.toast(net.dec(t[3]), 5) ue.log(net.dec(t[3])) end)
net.on("STEAMJOIN", function(t) menu.toast("Joining " .. net.dec(t[3]) .. "'s server from Steam…", 5) ue.log("joining from Steam via " .. net.dec(t[3])) end)

-- ------------------------------------------------------------------ menu gesture

local gestureStart = nil
local function menuGesture(me)
    -- Both hands held above the head for 1.2 s toggles the multiplayer menu.
    local up = me.lhand.Z > me.head.Z + 12 and me.rhand.Z > me.head.Z + 12
    if up then
        gestureStart = gestureStart or os.clock()
        if os.clock() - gestureStart > 1.2 then
            gestureStart = math.huge
            menu.toggle(me.head, me.yaw)
        end
    else
        gestureStart = nil
    end
end

local function headAndYaw() return pose.viewer() end

RegisterKeyBind(Key.M, { ModifierKey.CONTROL }, function()
    ExecuteInGameThread(function()
        local h, yaw = headAndYaw()
        if h then menu.toggle(h, yaw) end
    end)
end)

-- ------------------------------------------------------------------ tick

local errors = 0
local lastMapCheck = 0
local wasInSession = false
local diagItemMap, diagItemUntil = nil, 0   -- self-test: spawn an item once this map is loaded
local diagNext = 0
local aiRestoreChecked, aiRestoreRetryAt = false, 0
local onMapLogged = nil
local diagLog = 0
local TRACE = flag("diag_trace.flag")
local function step(name)
    if not TRACE then return end
    local f = io.open(MOD_DIR .. "trace.txt", "w")
    if f then f:write(os.date("%H:%M:%S "), name, "\n") f:close() end
end

combat.step = step

-- One failing subsystem must not stop the ones after it (the menu, and the gesture that opens it, run last).
local safeErrors = {}
local function safe(name, fn, ...)
    local ok, err = pcall(fn, ...)
    if not ok then
        local n = (safeErrors[name] or 0) + 1
        safeErrors[name] = n
        if n < 10 or n % 500 == 0 then ue.log(name .. " error: " .. tostring(err)) end
    end
end

local function tick()
    local me
    local inSession = net.state == "host" or net.state == "client"
    local line
    step("pose")
    line, me = pose.read()
    if inSession and line and sameMapCached and sameMapFor == wantMap and not maps.loading() then
        net.send(line)
    end

    step("net")
    net.tick()
    -- The reply can join or leave a session during this very frame.
    inSession = net.state == "host" or net.state == "client"

    -- MMA servers can switch the game's own AI fighters off (before the map loads, so they never spawn).
    -- The crash-restore must finish first: applyAi would otherwise save the crashed session's 0/0 as "the player's".
    if not aiRestoreChecked and ue.valid(ue.gi()) and os.clock() >= aiRestoreRetryAt then
        aiRestoreRetryAt = os.clock() + 2
        aiRestoreChecked = mma.restoreAfterCrash()
    end
    if aiRestoreChecked then mma.applyAi(inSession and net.gameMode == 1 and not net.aiFighters) end

    -- The session's map (host's choice, or the last map change) is what everyone should be on.
    if inSession and net.map ~= "" and net.map ~= wantMap then
        if wantMap then items.reset(false) combat.setSpawnPoint(nil) end
        setWant(net.map)
    end
    if inSession and wantMap and os.clock() - lastMapCheck > 2 then
        lastMapCheck = os.clock()
        local cur, curEnum = maps.current(), maps.currentEnum()
        local movedInGame = cur and cur ~= wantMap and curEnum ~= nil and curEnum ~= enumAtIntent and not maps.loading()
        if movedInGame and net.isHost then
            -- Host played normally and picked a map in the game's own menu: everyone follows.
            if os.clock() - followAt > 5 then
                followAt = os.clock()
                ue.log("host chose " .. cur .. " in the game; moving the session there")
                net.send("MAP " .. net.enc(cur))
            end
        elseif movedInGame and net.chooseMap then
            if os.clock() - followAt > 5 then
                followAt = os.clock()
                ue.log("chose " .. cur .. " in the game; asking the host to move the session")
                net.send("MAPREQ " .. net.enc(cur))
            end
        elseif maps.isLoaded(wantMap) then
            enumAtIntent = curEnum
            maps.resetTries()
            if onMapLogged ~= wantMap then
                onMapLogged = wantMap
                ue.log(string.format("on session map %s (game MapNames %s, levels [%s])", wantMap, tostring(maps.currentEnum()), table.concat(maps.loadedLevels(), ",")))
            end
        elseif not maps.loading() then
            if movedInGame and os.clock() - revertNoticeAt > 30 then
                revertNoticeAt = os.clock()
                menu.toast("The host picks the map in this server. Taking you back to " .. maps.label(wantMap) .. ".", 5)
            end
            if movedInGame then enumAtIntent = curEnum maps.resetTries() end   -- one capped attempt per detour
            maps.load(wantMap)
        end
    end

    -- Players are shown unless we know we're on a different map than the session. If the map can't be
    -- detected after loading it, assume we're there rather than hiding everyone.
    -- isLoaded walks the streamed levels (UFunction calls + strings) when the game's map enum doesn't match:
    -- re-check it 4x a second rather than every frame.
    local sameMap
    if not inSession or not wantMap or maps.loading() then
        sameMap, sameMapCached, sameMapAt, sameMapFor = false, false, -1, nil
    else
        if wantMap ~= sameMapFor or os.clock() - sameMapAt > 0.25 then
            sameMapFor, sameMapAt = wantMap, os.clock()
            -- After giving up on loading (the map can't be detected) still play, unless the game clearly reports a
            -- DIFFERENT known map: then items/enemies would be matched against the wrong level.
            local ok = maps.isLoaded(wantMap)
            -- Once we arrive, returning to the pre-travel map is a new choice.
            if ok then enumAtIntent = maps.currentEnum() end
            if not ok and maps.gaveUp(wantMap) then
                local cur = maps.current()
                ok = cur == nil or cur == wantMap
            end
            sameMapCached = ok
        end
        sameMap = sameMapCached
    end
    if inSession and sameMap and not combat.hasSpawnPoint() and me and not maps.loading() then
        local pawn = ue.pawn()
        if pawn then pcall(function() combat.setSpawnPoint(pawn:K2_GetActorLocation()) end) end
    end
    step("items")
    safe("items", items.tick, inSession and sameMap)
    step("enemies")
    safe("enemies", enemies.tick, inSession, sameMap)
    step("hud")
    safe("hud", combat.hudTick, me, inSession)
    step("post-hud")
    safe("mma", mma.tick, inSession and sameMap)
    if not inSession and wasInSession then
        items.reset(true) combat.reset() mma.reset() pcall(enemies.reset)
        followAt, lastMapCheck, onMapLogged = -1e9, -1e9, nil
        setWant(nil)   -- a Leave sends no DISC: forget the old session's map, or the next join may ask the host to move
    end
    wasInSession = inSession
    if inSession and sameMap then
        avatars.newFrame()
        for _, rp in pairs(net.remotes) do
            rp.score = net.scores[rp.id]
            local ok, err = pcall(avatars.update, rp)
            if not ok then ue.log("avatar update: " .. tostring(err)) avatars.destroy(rp.id) end
        end
        step("avatars")
        safe("avatars", avatars.sync, net.remotes)
        step("detect")
        if me and not combat.knockedOut then
            safe("detect", combat.detect, me)
            safe("enemy strikes", enemies.detect, me)
        end
    elseif next(avatars.list) then
        avatars.destroyAll()
    end

    step("diag")
    if diagItemMap and os.clock() > diagNext then
        diagNext = os.clock() + 2
        diagLog = (diagLog or 0) + 1
        if diagLog % 5 == 1 then
            local w = ue.world()
            ue.log("diag: world " .. (ue.valid(w) and w:GetFullName():sub(1, 90) or "?") .. " levels [" .. table.concat(maps.loadedLevels(), ",") .. "] loading=" .. tostring(maps.loading()))
        end
        if os.clock() > diagItemUntil then ue.log("diag: map " .. diagItemMap .. " never finished loading") diagItemMap = nil
        elseif maps.isLoaded(diagItemMap) and not maps.loading() then
            local a = items.spawnLocal(1)
            ue.log("diag: map " .. diagItemMap .. " loaded; test item spawn " .. (a and "ok" or "FAILED"))
            local pawn = ue.pawn()
            if pawn then ue.log("diag: pawn " .. pawn:GetFullName():sub(1, 90) .. " health " .. tostring(pawn:GetHealth())) end
            diagItemMap = nil
        end
    end

    step("gesture")
    if me then safe("gesture", menuGesture, me) end
    step("menu")
    safe("menu", menu.tick, me)
    step("gamemenu")
    safe("gamemenu", gamemenu.tick, me)
    step("end")
end

local function safeTick()
    local ok, err = pcall(tick)
    if not ok then
        errors = errors + 1
        if errors < 20 or errors % 500 == 0 then ue.log("tick error: " .. tostring(err)) end
    end
    return false   -- keep looping
end

menu.hookPointer()
if not flag("diag_nohook.flag") then items.installHooks() else ue.log("diag: item spawn hook disabled") end

if flag("diag_maps.flag") or flag("diag_spawn.flag") then
    local diag = require("diag")
    ExecuteInGameThreadWithDelay(40000, function()
        if flag("diag_maps.flag") then os.remove(MOD_DIR .. "diag_maps.flag") diag.scan_maps(0, 21, 30000, diag.test_spawn)
        else os.remove(MOD_DIR .. "diag_spawn.flag") diag.test_spawn() end
    end)
end

-- Self-tests driven by flag files (used during development and by tools/ingame_test.py).
ExecuteInGameThreadWithDelay(30000, function()
    if flag("diag_host.flag") then
        os.remove(MOD_DIR .. "diag_host.flag")
        local f = io.open(MOD_DIR .. "diag_map.txt", "r")
        local map = f and f:read("l") or "LvHome"
        if f then f:close() os.remove(MOD_DIR .. "diag_map.txt") end
        ue.log("diag: hosting test server on " .. map)
        -- HOST name max password visibility pvp ff map respawn port chooseMap mode rounds roundSecs ai
        local mode = flag("diag_mma.flag") and " 1 3 60 0" or ""
        if mode ~= "" then os.remove(MOD_DIR .. "diag_mma.flag") end
        net.send("HOST HMP%20Ingame%20Test 4 % 0 1 1 " .. map .. " 4 27791 1" .. mode)
        -- Once the map is in, the tick spawns a sandbox item so a joining test client can see it shared.
        diagItemMap, diagItemUntil = map, os.clock() + 120
    end
    if flag("diag_menu.flag") then
        os.remove(MOD_DIR .. "diag_menu.flag")
        local h, yaw = headAndYaw()
        if h then menu.openAt(h, yaw) ue.log("diag: menu opened") end
        ExecuteInGameThreadWithDelay(3000, function()
            local n = 0
            for _ in pairs(FindAllOf("BP_WidgetHolder_C") or {}) do n = n + 1 end
            ue.log("diag: widget holders in world = " .. n)
        end)
    end
end)

-- Start ticking once the game has finished booting.
ExecuteInGameThreadWithDelay(5000, function()
    if LoopInGameThreadAfterFrames then
        LoopInGameThreadAfterFrames(1, safeTick)
        ue.log("ticking every frame")
    else
        LoopInGameThreadWithDelay(11, safeTick)
        ue.log("ticking at ~90 Hz")
    end
end)
