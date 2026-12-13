-- Map state sync ("what happened to the map"): physics props, doors, bottles, chairs, windows ... that
-- every client already has because the level loads identically. This module only DETECTS; the wire path
-- is items.lua's (ObjKind.Level objects, id = FNV("World:ActorName") so it's the same on every machine):
--   * after the session map has settled, the level is scanned once per class (cached, spread over
--     frames, never a full FindAllOf per frame) for the prop classes below;
--   * a slice of the cached list is polled each frame (all of it about every POLL_PERIOD): an actor whose
--     location/rotation changed is handed to items.trackLevel(), which announces it and streams it at
--     ~15 Hz (capped per round) until it rests; remote machines follow it kinematically and release it at
--     rest. An idle tracked actor that moves again here is taken back with items.claim();
--   * an actor that vanishes (or a window whose pane breaks) is reported with items.reportDestroyed();
--     the Destroyed flag rides in the normal state flags, so the sidecar keeps it for late joiners and
--     every other machine destroys / breaks its copy (items.destroyHook, set below).
-- Called from items.tick (lazy require), so main.lua needs no wiring. Everything is pcall-protected.
local ue = require("ue")
local maps = require("maps")
local items = require("items")
local M = {}

-- Classes scanned for movable / destroyable map objects. FindAllOf may or may not include derived classes,
-- so concrete subclasses from dumps/all_bp_classes.txt are listed too (duplicates are removed by actor name).
local PROP_CLASSES = {
    "BP_Dynamic_Prop_C", "BP_Cone_C", "BP_VanDoor_C", "BP_Dumpste_C", "BP_LargeDumpster_C", "BP_Luggage_C",
    "BP_LuggageCart_C", "BP_Pallet_C", "BP_PlasticBarrel_C", "BP_TrashCan_C", "BP_Vase_C", "BP_Pumpkin_C",
    "BP_PumpkinSmall_C", "BP_SteelDrum_C", "BP_woodenBox_C", "BP_BaseDrumToms_C", "BP_CabinetSpeakers_C",
    "BP_CabinetSpeakersSlanted_C", "BP_DrumThrone_C", "BP_HiHat_C", "BP_RideCymbal_C", "BP_SnareDrum_C",
    "BP_SpeakerHead_C", "BP_Stratocaster_C", "BP_barstool_C", "BP_small_table_C",
    "BP_SimpleItemBase_C", "BP_RampageCanITEM_C", "BP_Cash_C", "BP_DollarBill_C", "BP_DollarStack_C",
    "BP_DollarStackTall_C", "BP_FireExtinguisher_C", "BP_HeavyBag_C", "BP_Fence_C", "BP_FlexFence_C",
    "BP_GarageDoor_C", "BP_Gate_C", "BP_hanging_light_C", "BP_BuffCrushable_C",
    "StaticMeshActor",                    -- only those simulating physics (checked below)
}
local WINDOW_CLASS = "BP_BreakableWindow_C"
local POLL_PERIOD = 0.15          -- s for one full pass over the cached list
local MAX_POLL_PER_TICK = 60
local MAX_CAND = 500
local SCAN_DELAY = 4              -- s after the map finished loading before scanning
local SETTLE = 7                  -- s after load before motion counts (props are still dropping into place)
local SCAN_STEP = 0.15            -- s between class scans (one FindAllOf each)
local RESCAN = 25                 -- s after the first pass for a second one (late-streamed sublevel actors)
local MOVE_DIST2 = 9              -- cm^2 moved between polls (3 cm)
local MOVE_ROT = 3                -- degrees summed over pitch/yaw/roll between polls
local MASS_GONE = 6               -- this many actors vanishing in one tick means a level unload, not breakage
local MAX_REPORT = 20             -- destroyed reports per second

local cand, seen = {}, {}
local readyAt, nextScan, scanIdx, passes, passAt = nil, 0, 1, 0, 0
local pollIdx = 1
local reportBudget, reportAt = MAX_REPORT, 0
local verify = {}                  -- windows we asked to break: { a, at }
local errCount = 0
local classes

local function logErr(what, err)
    errCount = errCount + 1
    if errCount < 15 or errCount % 200 == 0 then ue.log("worldsync " .. what .. ": " .. tostring(err)) end
end

local function prop(o, name)
    local ok, v = pcall(function() return o[name] end)
    if ok then return v end
end

local function isTemplate(a)
    local n = items.shortName(a)
    return n == nil or n:find("^Default__") ~= nil
end

function M.reset()
    if next(cand) == nil and readyAt == nil and passes == 0 then return end
    cand, seen, verify = {}, {}, {}
    readyAt, nextScan, scanIdx, passes, passAt, pollIdx = nil, 0, 1, 0, 0, 1
end

-- ------------------------------------------------------------------ windows

local function paneBroken(a)
    local pane = prop(a, "Pane")
    if not ue.valid(pane) then return true end
    local ok, vis = pcall(function() return pane:IsVisible() end)
    if ok and vis == false then return true end
    local f = prop(a, "forced break")
    return f == true
end

local function hidePane(a)
    local pane = prop(a, "Pane")
    if ue.valid(pane) then
        pcall(function() pane:SetVisibility(false, false) end)
        pcall(function() pane:SetCollisionEnabled(0) end)         -- ECollisionEnabled::NoCollision
    end
end

-- Break our copy of a window the other player broke: the game's glass component if there is one,
-- otherwise the blueprint's own bullet-hit path (checked a moment later), otherwise just remove the pane.
local function breakWindow(a, p)
    local done = false
    pcall(function()
        local glass = ue.find("/Script/Haymaker.HmkrBreakableGlassComponent", false)
        if not glass then return end
        local comps = a:K2_GetComponentsByClass(glass)
        if comps then
            comps:ForEach(function(_, c)
                c = c:get()
                if ue.valid(c) then c:Break(p) done = true end
            end)
        end
    end)
    if done then return end
    pcall(function() a["forced break"] = true end)
    pcall(function()
        a:HitByBullet(p, { X = 0, Y = 0, Z = -4000 }, { X = 0, Y = 0, Z = 1 }, prop(a, "Pane"), FName("None"), true)
    end)
    verify[#verify + 1] = { a = a, at = os.clock() }
end

items.destroyHook = function(a, p)
    local cls = items.classPath and items.classPath(a) or ""
    if cls:find(WINDOW_CLASS, 1, true) then breakWindow(a, p or a:K2_GetActorLocation())
    else ue.destroy(a) end
end

-- ------------------------------------------------------------------ scan

local function accept(a)
    if isTemplate(a) then return false end
    if items.worldName(a) == "?" then return false end
    if items.isPlacedInMap(a) then return true end
    return false
end

local function scanClass(name)
    local list = FindAllOf(name)
    if not list then return end
    local isWindow = name == WINDOW_CLASS
    for _, a in pairs(list) do
        if #cand >= MAX_CAND then break end
        if ue.valid(a) and accept(a) then
            local k = items.keyOf(a)
            if k and not seen[k] then
                local ok = true
                if name == "StaticMeshActor" then
                    ok = false
                    pcall(function()
                        local c = a:K2_GetRootComponent()
                        ok = ue.valid(c) and c:IsSimulatingPhysics(FName("None")) == true
                    end)
                end
                local ref = ok and items.refOf(a)
                if ref then
                    seen[k] = true
                    local p, r = a:K2_GetActorLocation(), a:K2_GetActorRotation()
                    cand[#cand + 1] = { a = a, key = k, ref = ref, p = p, r = r, window = isWindow }
                end
            end
        end
    end
end

local function scanStep(now)
    classes = classes or (function()
        local l = { WINDOW_CLASS }
        for _, c in ipairs(PROP_CLASSES) do l[#l + 1] = c end
        for _, it in ipairs(items.catalog or {}) do          -- map-placed weapons knocked about without being grabbed
            local short = it[2]:match("%.([^.]+)$")
            if short then l[#l + 1] = short end
        end
        return l
    end)()
    if scanIdx <= #classes then
        if now >= nextScan then
            nextScan = now + SCAN_STEP
            local name = classes[scanIdx]
            scanIdx = scanIdx + 1
            local ok, err = pcall(scanClass, name)
            if not ok then logErr("scan " .. name, err) end
            if scanIdx > #classes then
                passes = passes + 1
                passAt = now
                ue.log(string.format("worldsync: %d map objects watched (pass %d)", #cand, passes))
            end
        end
    elseif passes == 1 and now - passAt >= RESCAN then
        scanIdx = 1
    end
end

-- ------------------------------------------------------------------ poll

local function rotDelta(a, b)
    local function d(x, y) local v = math.abs(x - y) % 360 return v > 180 and 360 - v or v end
    return d(a.Pitch, b.Pitch) + d(a.Yaw, b.Yaw) + d(a.Roll, b.Roll)
end

-- Returns "gone" when the actor vanished / the window broke, true when it moved, false otherwise.
local function pollOne(c)
    local a = c.a
    if not ue.valid(a) then return "gone" end
    if c.window then
        if paneBroken(a) then return "gone" end
        return false
    end
    local p, r = a:K2_GetActorLocation(), a:K2_GetActorRotation()
    local dx, dy, dz = p.X - c.p.X, p.Y - c.p.Y, p.Z - c.p.Z
    local moved = dx * dx + dy * dy + dz * dz > MOVE_DIST2 or rotDelta(r, c.r) > MOVE_ROT
    c.p, c.r = p, r
    return moved
end

local function pollSlice(now, dt)
    local n = #cand
    if n == 0 then return end
    local per = math.min(MAX_POLL_PER_TICK, math.max(1, math.ceil(n * math.max(dt, 0.008) / POLL_PERIOD)))
    local settled = now - readyAt >= SETTLE
    local goneNow, goneList = 0, {}
    if now - reportAt >= 1 then reportAt, reportBudget = now, MAX_REPORT end
    for _ = 1, math.min(per, n) do
        if pollIdx > #cand then pollIdx = 1 end
        local c = cand[pollIdx]
        local res = pollOne(c)
        if res == "gone" then
            goneNow = goneNow + 1
            goneList[#goneList + 1] = pollIdx
            pollIdx = pollIdx + 1
        else
            pollIdx = pollIdx + 1
            if res and settled then
                local e = items.byActor[c.key]
                if not e then items.trackLevel(c.a)
                elseif not e.localAuth and not e.follow and not e.heldHere then items.claim(e) end
            end
        end
    end
    -- Remove vanished actors (last index first). A burst of them is a level unloading: forget quietly.
    for i = #goneList, 1, -1 do
        local c = cand[goneList[i]]
        table.remove(cand, goneList[i])
        seen[c.key] = nil
        if goneNow < MASS_GONE and settled and reportBudget > 0 and not maps.loading() then
            reportBudget = reportBudget - 1
            local ok, err = pcall(items.reportDestroyed, c.ref, c.p, c.r)
            if not ok then logErr("report", err) end
        end
    end
    if pollIdx > #cand then pollIdx = 1 end
end

local function pollVerify(now)
    for i = #verify, 1, -1 do
        local v = verify[i]
        if now - v.at >= 0.6 then
            table.remove(verify, i)
            if ue.valid(v.a) and not paneBroken(v.a) then pcall(hidePane, v.a) end    -- BP path didn't break it
        end
    end
end

function M.tick(now, dt)
    if maps.loading() then M.reset() return end
    readyAt = readyAt or now
    if now - readyAt < SCAN_DELAY then return end
    scanStep(now)
    pollSlice(now, dt)
    if #verify > 0 then pollVerify(now) end
end

function M.count() return #cand end

return M
