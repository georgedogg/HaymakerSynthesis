-- Networked sandbox items: the game's own weapon/prop actors (everything derived from the native
-- /Script/Haymaker.SimpleWeaponBase), shared so every player sees the same items in the same places.
--
--   * Spawned items (our Spawn Items menu, or the game's own sandbox menu) are announced with their
--     class path; other players spawn the same class as a local copy.
--   * Items placed in the map exist on every client already; they're matched by "World:ActorName"
--     and only start syncing once someone picks one up.
--   * The player holding or last throwing an item controls it and streams its transform; everyone
--     else moves their copy kinematically to follow, then hands it back to local physics at rest.
local ue = require("ue")
local net = require("net")
local maps = require("maps")
local M = { byId = {}, byActor = {} }

local BASE = "/Script/Haymaker.SimpleWeaponBase"
local SEND_INTERVAL = 1 / 30
local REST_SPEED = 4           -- cm/s below which a released item counts as settled
local REST_TIME = 0.6          -- s of stillness before the controller lets go
local STALE = 1.5              -- s without updates before a followed item returns to local physics

-- Spawnable catalog: every sandbox weapon class in this build (from the reflection dump).
local C = "/Game/External_Content/"
M.catalog = {
    { "Steel Bat", C .. "BP_SteelBat.BP_SteelBat_C" }, { "Steel Pipe", C .. "BP_SteelPipee.BP_SteelPipee_C" },
    { "Sledgehammer", C .. "BP_SledgeHammer.BP_SledgeHammer_C" }, { "Crowbar", C .. "BP_Crowbar.BP_Crowbar_C" },
    { "Claw Hammer", C .. "BP_clawhammer.BP_clawhammer_C" }, { "Rebar", C .. "BP_RebarWeapon.BP_RebarWeapon_C" },
    { "Baton", C .. "BP_Baton.BP_Baton_C" }, { "Heavy Bolo", C .. "BP_HeavyBolo.BP_HeavyBolo_C" },
    { "Brass Knuckles", C .. "BP_BrassKnuckles.BP_BrassKnuckles_C" }, { "Kitchen Knife", C .. "BP_KitchenKnife.BP_KitchenKnife_C" },
    { "Balisong", C .. "BP_Balisong.BP_Balisong_C" }, { "Gerber Knife", C .. "BP_GerberMark2.BP_GerberMark2_C" },
    { "Gravity Knife", C .. "BP_GravityKnife.BP_GravityKnife_C" }, { "Beer Bottle", C .. "BP_BeerBottle.BP_BeerBottle_C" },
    { "Whiskey Bottle", C .. "BP_JimBeamBottle.BP_JimBeamBottle_C" }, { "Brick", C .. "BP_BrickWeapon.BP_BrickWeapon_C" },
    { "Rock", C .. "BP_RockWeapon.BP_RockWeapon_C" }, { "Pool Ball", C .. "BP_Pool_Ball.BP_Pool_Ball_C" },
    { "Drink Can", C .. "BP_LiquidLifeCan.BP_LiquidLifeCan_C" }, { "Rampage Can", C .. "BP_RampageCan.BP_RampageCan_C" },
    { "Pipe Bomb", C .. "BP_pipebomb.BP_pipebomb_C" }, { "Revolver", "/Game/RevolverV2/SkeletalMesh/BP_Revolver.BP_Revolver_C" },
}

-- ------------------------------------------------------------------ ids

local salt = math.random(0, 255)
local counter = 0
local function newId()
    counter = counter % 65535 + 1
    return (net.localId or 0) * 16777216 + salt * 65536 + counter
end

-- Must match GameSession.LevelObjectId (FNV-1a, low 24 bits, 0xFF prefix).
local function levelId(ref)
    local h = 2166136261
    for i = 1, #ref do h = ((h ~ ref:byte(i)) * 16777619) & 0xFFFFFFFF end
    return 0xFF000000 | (h & 0xFFFFFF)
end

-- ------------------------------------------------------------------ actor helpers

local baseClass
local function isItem(a)
    if not ue.valid(a) then return false end
    baseClass = baseClass or ue.find(BASE, false)
    if not baseClass then return false end
    local ok, r = pcall(function() return a:IsA(baseClass) end)
    return ok and r
end

local function key(a) return a:GetFullName() end

local function worldName(a)
    local ok, n = pcall(function() return a:GetOuter():GetOuter():GetFName():ToString() end)
    return ok and n or "?"
end

local function persistentName()
    local ok, n = pcall(function() return ue.world():GetFName():ToString() end)
    return ok and n or "LvBase"
end

local function root(a)
    local ok, c = pcall(function() return a:K2_GetRootComponent() end)
    if ok and ue.valid(c) then return c end
end

local function readState(a)
    local p = a:K2_GetActorLocation()
    local qx, qy, qz, qw = ue.rot2quat(a:K2_GetActorRotation())
    local v = a:GetVelocity()
    return p, { qx, qy, qz, qw }, v
end

local function stateArgs(p, q, v, flags)
    return string.format("%.1f %.1f %.1f %.5f %.5f %.5f %.5f %.0f %.0f %.0f %d",
        p.X, p.Y, p.Z, q[1], q[2], q[3], q[4], v.X, v.Y, v.Z, flags)
end

local function setPhysics(e, on)
    local c = root(e.actor)
    if not c then return end
    if e.origPhysics == nil then
        local ok, sim = pcall(function() return c:IsSimulatingPhysics(FName("None")) end)
        e.origPhysics = ok and sim or false
    end
    pcall(function() c:SetSimulatePhysics(on and e.origPhysics or false) end)
end

local function heldActors()
    local held = {}
    local pawn = ue.pawn()
    if not pawn then return held end
    for _, h in ipairs({ "HandLeft", "HandRight" }) do
        pcall(function()
            local hand = pawn[h]
            if ue.valid(hand) then
                local a = hand["Grabbed Actor"]
                if ue.valid(a) then held[key(a)] = a end
            end
        end)
    end
    return held
end

-- ------------------------------------------------------------------ registry

local function register(id, actor, kind, ref, creator)
    local e = { id = id, actor = actor, kind = kind, ref = ref, creator = creator, key = key(actor),
                localAuth = false, lastSent = 0, still = 0, follow = nil }
    M.byId[id] = e
    M.byActor[e.key] = e
    return e
end

local function unregister(e)
    M.byId[e.id] = nil
    if e.key then M.byActor[e.key] = nil end
end

local function inSession() return net.state == "host" or net.state == "client" end

local function announce(e, held)
    if not inSession() then return end
    local p, q, v = readState(e.actor)
    net.send(string.format("OA %d %d %s %s", e.id, e.kind, net.enc(e.ref), stateArgs(p, q, v, held and 1 or 0)))
end

-- Start syncing an item this player just touched or spawned.
local function adopt(a, spawnedHere)
    local k = key(a)
    local e = M.byActor[k]
    if e then return e end
    local wn = worldName(a)
    if not spawnedHere and wn ~= persistentName() then
        local ref = wn .. ":" .. a:GetFName():ToString()
        e = register(levelId(ref), a, 1, ref, net.localId)
    else
        local ref = a:GetClass():GetFullName():gsub("^%S+%s+", "")   -- "BlueprintGeneratedClass /Game/..." -> path
        e = register(newId(), a, 0, ref, net.localId)
        e.mine = true
    end
    announce(e, not spawnedHere)
    return e
end

-- Find this client's copy of a map-placed actor named "World:ActorName".
local function findLevelActor(ref)
    local wn, an = ref:match("^(.-):(.+)$")
    if not wn then return nil end
    local found
    pcall(function()
        local w = ue.world()
        local function try(level)
            if found or not ue.valid(level) then return end
            local path = level:GetFullName():gsub("^%S+%s+", "")
            local a = StaticFindObject(path .. "." .. an)
            if ue.valid(a) and worldName(a) == wn then found = a end
        end
        try(w.PersistentLevel)
        w.StreamingLevels:ForEach(function(_, sl)
            sl = sl:get()
            if ue.valid(sl) then try(sl:GetLoadedLevel()) end
        end)
    end)
    return found
end

-- ------------------------------------------------------------------ public API

M.spawningProxy = false

-- Spawn catalog item i in front of the local player (works offline too).
function M.spawnLocal(i)
    local item = M.catalog[i]
    local pawn = ue.pawn()
    if not (item and pawn) then return nil end
    local cam = pawn.VRCameraComponent
    local h, yaw = cam:K2_GetComponentLocation(), cam:K2_GetComponentRotation().Yaw
    local r = math.rad(yaw)
    local loc = ue.vec(h.X + math.cos(r) * 55, h.Y + math.sin(r) * 55, h.Z - 35)
    local cls = ue.find(item[2])
    if not cls then ue.log("item class not found: " .. item[2]) return nil end
    M.spawningProxy = true
    local a = ue.spawn(cls, loc, { Pitch = 0, Yaw = yaw + 90, Roll = 0 })
    M.spawningProxy = false
    if not a then return nil end
    ue.log("spawned " .. item[1])
    if inSession() then adopt(a, true) end
    return a
end

-- Remove the items this player spawned (everyone loses them).
function M.clearMine()
    local n = 0
    for _, e in pairs(M.byId) do
        if e.mine then
            if inSession() then net.send("OD " .. e.id) end
            ue.destroy(e.actor)
            unregister(e)
            n = n + 1
        end
    end
    return n
end

-- Forget everything (map change / leaving): remote players' spawned items vanish, map items go back to physics.
function M.reset(keepMine)
    for _, e in pairs(M.byId) do
        if e.kind == 0 and not (keepMine and e.mine) then ue.destroy(e.actor)
        elseif ue.valid(e.actor) and e.follow then setPhysics(e, true) end
        unregister(e)
    end
end

-- E OBJ id creator kind ref authority <state>
function M.onAnnounce(t)
    local id, creator, kind, ref = tonumber(t[3]), tonumber(t[4]), tonumber(t[5]), net.dec(t[6])
    local p = ue.vec(tonumber(t[8]), tonumber(t[9]), tonumber(t[10]))
    local rot = ue.quat2rot(tonumber(t[11]), tonumber(t[12]), tonumber(t[13]), tonumber(t[14]))
    local existing = M.byId[id]
    if existing and ue.valid(existing.actor) then
        existing.localAuth = false
        existing.follow = { p = p, rot = rot, v = ue.vec(0, 0, 0), at = os.clock() }
        setPhysics(existing, false)
        return
    end
    local a
    if kind == 1 then
        a = findLevelActor(ref)
    else
        local cls = ue.find(ref)
        if cls then
            M.spawningProxy = true
            a = ue.spawn(cls, p, rot)
            M.spawningProxy = false
        end
    end
    if not ue.valid(a) then ue.log("can't create shared item " .. ref) return end
    local e = register(id, a, kind, ref, creator)
    ue.log(string.format("shared item #%d from player %d: %s", id, creator, ref:match("[^/.]+$") or ref))
    e.follow = { p = p, rot = rot, v = ue.vec(0, 0, 0), at = os.clock() }
    setPhysics(e, false)
end

function M.onDestroy(t)
    local e = M.byId[tonumber(t[3])]
    if not e then return end
    if e.kind == 0 then ue.destroy(e.actor) elseif e.follow then setPhysics(e, true) end
    unregister(e)
end

-- O id authority <state>: newest transform from whoever controls the item.
function M.onState(t)
    local e = M.byId[tonumber(t[2])]
    if not e or not ue.valid(e.actor) then return end
    if e.localAuth and e.heldHere then return end            -- we're holding it: our hand wins
    if e.localAuth then e.localAuth = false end
    local flags = tonumber(t[14])
    e.follow = e.follow or {}
    local f = e.follow
    f.p = ue.vec(tonumber(t[4]), tonumber(t[5]), tonumber(t[6]))
    f.rot = ue.quat2rot(tonumber(t[7]), tonumber(t[8]), tonumber(t[9]), tonumber(t[10]))
    f.v = ue.vec(tonumber(t[11]), tonumber(t[12]), tonumber(t[13]))
    f.at = os.clock()
    f.rest = flags & 2 ~= 0
    setPhysics(e, false)
end

-- New SimpleWeaponBase objects, queued until they're fully constructed.
local pending = {}
local lastLoadingAt = -1e9
function M.installHooks()
    local ok, err = pcall(function()
        NotifyOnNewObject(BASE, function(obj)
            if not M.spawningProxy then pending[#pending + 1] = { obj = obj, at = os.clock() } end
        end)
    end)
    ue.log(ok and "item spawn hook installed" or ("item spawn hook failed: " .. tostring(err)))
end

local lastSend = 0
function M.tick(sameMap)
    local now = os.clock()
    if maps.loading() then lastLoadingAt = now end
    if not inSession() or not sameMap then pending = {} return end

    -- Items the game spawned at runtime (its sandbox menu) are shared like ours.
    if #pending > 0 then
        local keep = {}
        for _, p in ipairs(pending) do
            if now - p.at < 0.5 then keep[#keep + 1] = p
            elseif ue.valid(p.obj) and now - lastLoadingAt > 5 then
                local a = p.obj
                local fromMap = false
                pcall(function() fromMap = a.bNetStartup or ue.valid(a["Spawn Mother"]) end)
                if not fromMap and worldName(a) == persistentName() and not M.byActor[key(a)] then
                    pcall(adopt, a, true)
                end
            end
        end
        pending = keep
    end

    -- Picking something up makes us its controller.
    local held = heldActors()
    for k, a in pairs(held) do
        local e = M.byActor[k]
        if not e and isItem(a) then e = adopt(a, false) end
        if e then
            if not e.localAuth then
                e.localAuth = true
                if e.follow then e.follow = nil setPhysics(e, true) end
            end
            e.still = 0
        end
    end

    local doSend = now - lastSend >= SEND_INTERVAL
    if doSend then lastSend = now end
    for id, e in pairs(M.byId) do
        if not ue.valid(e.actor) then
            -- Broken bottle, exploded pipe bomb, cleared by the game: tell everyone if it was ours.
            if e.kind == 0 and (e.mine or e.localAuth) then net.send("OD " .. id) end
            unregister(e)
        elseif e.localAuth then
            e.heldHere = held[e.key] ~= nil
            if doSend then
                local p, q, v = readState(e.actor)
                local speed = math.sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z)
                local since = e.lastSent > 0 and (now - e.lastSent) or 0
                if e.heldHere or speed > REST_SPEED then e.still = 0 else e.still = e.still + since end
                local rest = not e.heldHere and e.still >= REST_TIME
                net.send(string.format("OS %d %s", id, stateArgs(p, q, v, (e.heldHere and 1 or 0) | (rest and 2 or 0))))
                e.lastSent = now
                if rest then e.localAuth = false end                 -- settled: stop streaming, anyone may take it
            end
        elseif e.follow then
            local f = e.follow
            local age = now - f.at
            if f.rest or age > STALE then
                pcall(function() e.actor:K2_SetActorLocationAndRotation(f.p, f.rot, false, {}, true) end)
                e.follow = nil
                setPhysics(e, true)
            else
                -- Ease toward the newest transform, extrapolating a little with its velocity.
                local lead = math.min(age, 0.1)
                local tx, ty, tz = f.p.X + f.v.X * lead, f.p.Y + f.v.Y * lead, f.p.Z + f.v.Z * lead
                pcall(function()
                    local cur = e.actor:K2_GetActorLocation()
                    local k = 0.45
                    local loc = ue.vec(cur.X + (tx - cur.X) * k, cur.Y + (ty - cur.Y) * k, cur.Z + (tz - cur.Z) * k)
                    local rot = ue.math():RLerp(e.actor:K2_GetActorRotation(), f.rot, k, true)
                    e.actor:K2_SetActorLocationAndRotation(loc, rot, false, {}, true)
                end)
            end
        end
    end
end

-- Weapon held in a hand (for combat): returns actor or nil.
function M.heldWeapon(handProp)
    local pawn = ue.pawn()
    if not pawn then return nil end
    local a
    pcall(function() a = pawn[handProp]["Grabbed Actor"] end)
    if isItem(a) then return a end
end

function M.count()
    local n, mine = 0, 0
    for _, e in pairs(M.byId) do n = n + 1 if e.mine then mine = mine + 1 end end
    return n, mine
end

return M
