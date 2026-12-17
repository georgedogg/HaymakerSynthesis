-- Networked sandbox items: the game's own weapon/prop actors (everything derived from the native
-- /Script/Haymaker.SimpleWeaponBase), shared so every player sees the same items in the same places.
--
--   * Items a player spawns with the game's own sandbox weapon menu are announced with their class
--     path; other players spawn the same class as a local copy. Detection: NotifyOnNewObject on the
--     weapon base class, plus a hook on the menu's "Weapon Icon clicked" when that blueprint is loaded.
--   * Items placed in the map exist on every client already; they're matched by "World:ActorName"
--     and only start syncing once someone picks one up. Items made by a map's BP_WeaponSpawner are
--     matched through their spawner ("World:Spawner>ClassPath"), since every client's spawner makes its own.
--   * The player holding, throwing or spawning an item controls it and streams its transform; everyone
--     else moves their copy kinematically to follow, then hands it back to local physics at rest.
--   * Anything a hand grabs (hand.GrabbedComponent's owner, not only SimpleWeaponBase items) is shared the
--     same way. worldsync.lua scans the level for physics props / windows, hands moving ones to
--     trackLevel() here, and reports broken/destroyed ones through reportDestroyed(): a destroyed
--     level object is an ordinary OA/OS record with the Destroyed flag bit (4), so the sidecar keeps it
--     and replays it to late joiners with no protocol change.
local ue = require("ue")
local net = require("net")
local maps = require("maps")
local M = { byId = {}, byActor = {} }

local BASE = "/Script/Haymaker.SimpleWeaponBase"
-- The game's weapon menus (sandbox menu and the arena scoreboard); both are in the object dump.
local MENU_FNS = {
    "/Game/BPW_Sandbox_Menu.BPW_Sandbox_Menu_C:Weapon Icon clicked",
    "/Game/BPW_Arena_Scoreboard.BPW_Arena_Scoreboard_C:Weapon Icon clicked",
}
local SEND_INTERVAL = 1 / 30
local LEVEL_INTERVAL = 1 / 15      -- map objects that are merely moving (not held) stream at this rate
local LEVEL_BUDGET = 8             -- max map-object state lines per send round
local MAX_LEVEL = 150              -- tracked map objects (the sidecar caps all objects at 256)
local FLAG_HELD, FLAG_REST, FLAG_DESTROYED = 1, 2, 4
local REST_SPEED = 4           -- cm/s below which a released item counts as settled
local REST_TIME = 0.6          -- s of stillness before the controller lets go
local STALE = 1.5              -- s without updates before a followed item returns to local physics
local NEW_ITEM_DELAY = 0.3     -- s after construction before a new actor is inspected (transform/props set)
local MENU_WINDOW = 2.0        -- s after a weapon-menu click in which new items count as menu spawns
local LOAD_GUARD = 5           -- s after level loading in which unexplained new items are ignored
local READY_DELAY = 1.0        -- s on the session map before remote items are created (collision loaded)
local WAIT_LEVEL = 20          -- s to keep looking for a map item that hasn't streamed in yet
local SPAWNER_FALLBACK = 5     -- s to wait for our own spawner's copy before spawning one
local SPAWNS_PER_TICK = 4
local SNAP_DIST = 250          -- cm: farther than this, a follower jumps instead of easing
local FOLLOW_RATE = 35         -- 1/s easing rate toward the newest remote transform

-- Spawnable catalog (only used by spawnLocal / the self-test now; the game's own menu is the UI).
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

local pending = {}             -- new SimpleWeaponBase objects, inspected once constructed
local waiting = {}             -- id -> announced item not created here yet
local menuAt = -1e9            -- last weapon-menu click
local lastLoadingAt = -1e9
local readySince = nil
local lastTick = nil
local errCount = 0
local ws, wsTried
local function worldsync()      -- loaded lazily (it requires this module); no main.lua wiring needed
    if not wsTried then
        wsTried = true
        local ok, m = pcall(require, "worldsync")
        if ok then ws = m else ue.log("worldsync unavailable: " .. tostring(m)) end
    end
    return ws
end
local noAdopt = {}             -- grabbed actors that can't be shared, until os.clock()
M.gone = {}                    -- level object ids already destroyed (either side)
M.destroyHook = function(a) ue.destroy(a) end   -- worldsync swaps in glass-aware breaking

local function logErr(what, err)
    errCount = errCount + 1
    if errCount < 20 or errCount % 200 == 0 then ue.log("items " .. what .. ": " .. tostring(err)) end
end

-- ------------------------------------------------------------------ ids

local salt = math.random(0, 255)
local counter = 0
local function newId()
    local id
    repeat
        counter = counter % 65535 + 1
        id = (net.localId or 0) * 16777216 + salt * 65536 + counter
    until not M.byId[id] and not waiting[id]
    return id
end

-- Must match GameSession.LevelObjectId (FNV-1a, low 24 bits, 0xFF prefix).
local function levelId(ref)
    local h = 2166136261
    for i = 1, #ref do h = ((h ~ ref:byte(i)) * 16777619) & 0xFFFFFFFF end
    return 0xFF000000 | (h & 0xFFFFFF)
end

-- ------------------------------------------------------------------ actor helpers

local function prop(o, name)
    local ok, v = pcall(function() return o[name] end)
    if ok then return v end
end

local baseClass
local function isItem(a)
    if not ue.valid(a) then return false end
    baseClass = baseClass or ue.find(BASE, false)
    if not baseClass then return false end
    local ok, r = pcall(function() return a:IsA(baseClass) end)
    return ok and r == true
end

local function key(a)
    local ok, k = pcall(function() return a:GetFullName() end)
    if ok then return k end
end

local function shortName(a)
    local ok, n = pcall(function() return a:GetFName():ToString() end)
    return ok and n or nil
end

local function worldName(a)
    local ok, n = pcall(function() return a:GetOuter():GetOuter():GetFName():ToString() end)
    if not (ok and n) then return "?" end
    return (n:gsub("_LevelInstance_%d+$", ""))      -- same on every machine however often maps were loaded
end

local function persistentName()
    local ok, n = pcall(function() return ue.world():GetFName():ToString() end)
    return ok and n or "LvBase"
end

local function classPath(a)
    local ok, p = pcall(function() return a:GetClass():GetFullName() end)
    if ok and p then return (p:gsub("^%S+%s+", "")) end   -- "BlueprintGeneratedClass /Game/..." -> path
end

local function isTemplate(a)
    local n = shortName(a)
    return n == nil or n:find("^Default__") ~= nil
end

-- Loaded with the level (AActor::bNetStartup, set for every actor a level brings with it).
local function placedInMap(a)
    local v = prop(a, "bNetStartup")
    return v == true or v == 1
end

-- BP_SimpleWeaponBase_C "Spawn Mother": the map's BP_WeaponSpawner that made this item.
local function spawnMother(a)
    local m = prop(a, "Spawn Mother")
    if ue.valid(m) then return m end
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

-- Load a sandbox class by path. Weapon classes are normally resident (the game's weapon table
-- references them); otherwise load the package, then the cooked asset name. Failures are remembered.
local badClass = {}
local function loadClass(path)
    if badClass[path] and os.clock() < badClass[path] then return nil end
    local cls = ue.find(path)
    if not cls then
        local asset = path:gsub("_C$", "")
        if asset ~= path then pcall(LoadAsset, asset) cls = ue.find(path, false) end
    end
    if not cls then badClass[path] = os.clock() + 60 end
    return cls
end

-- Spawn without our new-object hook treating it as a player's spawn.
M.spawningProxy = false
local function spawnQuiet(cls, loc, rot)
    M.spawningProxy = true
    local ok, a = pcall(ue.spawn, cls, loc, rot)
    M.spawningProxy = false                                   -- always reset, even if the spawn threw
    if ok and ue.valid(a) then return a end
end

local function setPhysics(e, on)
    local c = root(e.actor)
    if not c then return end
    if e.origPhysics == nil then
        local ok, sim = pcall(function() return c:IsSimulatingPhysics(FName("None")) end)
        e.origPhysics = ok and sim == true
    end
    pcall(function() c:SetSimulatePhysics(on and e.origPhysics or false) end)
    e.physOff = not on
end

-- The item's blueprint re-enables simulation in some events (hits, buffs); keep followed copies kinematic.
local function keepKinematic(e, now)
    if now - (e.physCheck or 0) < 0.25 then return end
    e.physCheck = now
    local c = root(e.actor)
    if not c then return end
    local ok, sim = pcall(function() return c:IsSimulatingPhysics(FName("None")) end)
    if ok and sim then pcall(function() c:SetSimulatePhysics(false) end) end
end

-- Hand a followed item back to local physics at the last received transform.
local function release(e, f)
    pcall(function() e.actor:K2_SetActorLocationAndRotation(f.p, f.rot, false, {}, true) end)
    e.follow = nil
    setPhysics(e, true)
    -- Controller just went silent mid-flight: keep its motion (not for old states of late-created copies).
    if not f.rest and f.v and e.origPhysics and f.at and os.clock() - f.at < STALE + 0.5 then
        local c = root(e.actor)
        if c then pcall(function() c:SetPhysicsLinearVelocity(f.v, false, FName("None")) end) end
    end
end

local pawnClass, handClass
local function isPawnOrHand(a)
    pawnClass = pawnClass or ue.find("/Script/Engine.Pawn", false)
    handClass = handClass or ue.find("/Script/Haymaker.VRHandBase", false)
    local ok, r = pcall(function()
        return (pawnClass and a:IsA(pawnClass)) or (handClass and a:IsA(handClass))
    end)
    return not ok or r == true      -- unknown: treat as unshareable
end

-- The actor a hand is holding: the physics hand's "Grabbed Actor" (weapons/props it picked up) or, for any
-- other grab, the owner of BP_VRHand's GrabbedComponent. Enemies/bodies (pawns) and hands are never shared here.
local function grabbedActor(hand)
    local a = hand["Grabbed Actor"]
    if not ue.valid(a) then
        local c = hand.GrabbedComponent
        if ue.valid(c) then a = c:GetOwner() end
    end
    if ue.valid(a) and not isPawnOrHand(a) then return a end
end

local function locked(e, now)
    return e and e.follow and e.follow.held and now - e.follow.at < STALE
end

local function heldActors(now)
    local held = {}
    local pawn = ue.pawn()
    if not pawn then return held end
    for _, h in ipairs({ "HandLeft", "HandRight" }) do
        pcall(function()
            local hand = pawn[h]
            if ue.valid(hand) then
                local a = grabbedActor(hand)
                if a then
                    local k = key(a)
                    local e = k and M.byActor[k]
                    if locked(e, now) then
                        -- Release only this contested grip. Both hands may be on the same weapon.
                        e.releaseAt = e.releaseAt or {}
                        if now >= (e.releaseAt[h] or 0) then
                            e.releaseAt[h] = now + 0.10
                            local ok, err = pcall(function() hand:Release() end)
                            if not ok then logErr("release contested grip", err) end
                            setPhysics(e, false)
                        end
                    elseif k then held[k] = a end
                end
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
    if e.key then M.byActor[e.key] = e end
    return e
end

local function unregister(e)
    if M.byId[e.id] == e then M.byId[e.id] = nil end
    if e.key and M.byActor[e.key] == e then M.byActor[e.key] = nil end
end

local function inSession() return net.state == "host" or net.state == "client" end

local function announce(e, held)
    if not inSession() then return end
    local p, q, v = readState(e.actor)
    net.send(string.format("OA %d %d %s %s", e.id, e.kind, net.enc(e.ref), stateArgs(p, q, v, held and 1 or 0)))
end

-- Start syncing an item this player just spawned (spawnedHere) or picked up. We control it from here.
local function adopt(a, spawnedHere, notHeld)
    local k = key(a)
    if not k then return nil end
    local e = M.byActor[k]
    if e then return e end
    local kind, ref, id
    local mother = not spawnedHere and spawnMother(a)
    if not spawnedHere and not mother and (placedInMap(a) or worldName(a) ~= persistentName()) then
        local n = shortName(a)
        if not n then return nil end
        kind, ref = 1, worldName(a) .. ":" .. n
    elseif mother then
        local mn, cp = shortName(mother), classPath(a)
        if not (mn and cp) then return nil end
        -- A simultaneous first grab at the same map spawner must use the same network ID.
        local base = worldName(mother) .. ":" .. mn .. ">" .. cp .. "#"
        local n = 1
        ref = base .. n
        while M.byId[levelId(ref)] or waiting[levelId(ref)] or M.gone[levelId(ref)] do n = n + 1 ref = base .. n end
        kind = 1
    else
        ref = classPath(a)
        if not ref or not ref:find("^/Game/") then return nil end    -- only blueprint props can be respawned remotely
        kind, id = 0, newId()
    end
    if kind == 1 then
        id = levelId(ref)
        if M.byId[id] then return nil end                      -- 24-bit hash clash with another tracked item
    end
    e = register(id, a, kind, ref, net.localId)
    e.mine = kind == 0
    e.localAuth = true                                        -- stream it until it settles
    announce(e, not spawnedHere and not notHeld)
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

-- "World:Spawner>ClassPath[#n]": our own spawner's untracked item of that class, nearest to p.
local function findSpawnerItem(ref, p)
    local wn, sn, cls = ref:match("^(.-):([^>]+)>([^#]+)")
    if not wn then return nil, nil end
    local mother = findLevelActor(wn .. ":" .. sn)
    local short = cls:match("%.([^.]+)$")
    if not (mother and short) then return nil, cls end
    local mk = key(mother)
    local best, bestD
    for _, a in pairs(FindAllOf(short) or {}) do
        if ue.valid(a) and not isTemplate(a) then
            local k = key(a)
            local m = k and not M.byActor[k] and spawnMother(a)
            if m and key(m) == mk then
                local ok, l = pcall(function() return a:K2_GetActorLocation() end)
                if ok and l then
                    local d = (l.X - p.X) ^ 2 + (l.Y - p.Y) ^ 2 + (l.Z - p.Z) ^ 2
                    if not bestD or d < bestD then best, bestD = a, d end
                end
            end
        end
    end
    return best, cls
end

-- Create (or find) the local copy of an announced item. Returns true when done (created or given up).
local function create(w, now)
    local a, proxy
    if w.destroyed then
        -- Broken/removed on another machine: do the same to our copy of the map object once it exists here.
        a = findLevelActor(w.ref)
        if ue.valid(a) then
            local k = key(a)
            local other = k and M.byActor[k]
            if other then unregister(other) end
            pcall(M.destroyHook, a, w.p)
            return true
        end
        return now - w.since > WAIT_LEVEL                      -- not there (already gone): give up quietly
    end
    if w.kind == 1 then
        if w.ref:find(">", 1, true) then
            local cls
            a, cls = findSpawnerItem(w.ref, w.p)
            if not ue.valid(a) and cls and now - w.since >= SPAWNER_FALLBACK then
                local c = loadClass(cls)
                if c then a = spawnQuiet(c, w.p, w.rot) proxy = true end
            end
        else
            a = findLevelActor(w.ref)
        end
        if not ue.valid(a) then
            if now - w.since > WAIT_LEVEL then ue.log("can't find shared map item " .. w.ref) return true end
            return false
        end
    else
        local cls = loadClass(w.ref)
        if not cls then ue.log("can't load shared item class " .. w.ref) return true end
        a = spawnQuiet(cls, w.p, w.rot)
        if not a then ue.log("can't spawn shared item " .. w.ref) return true end
        proxy = true
    end
    local k = key(a)
    local other = k and M.byActor[k]
    if other then unregister(other) end
    local e = register(w.id, a, w.kind, w.ref, w.creator)
    e.proxy = proxy
    e.follow = { p = w.p, rot = w.rot, v = w.v, at = w.at, rest = w.rest, held = w.held }
    setPhysics(e, false)
    ue.log(string.format("shared item #%d from player %d: %s", w.id, w.creator or -1, w.ref:match("[^/.]+$") or w.ref))
    if w.rest then release(e, e.follow) end                   -- at rest: place it and let local physics hold it
    return true
end

local function parseState(t, i)
    local n = {}
    for j = 0, 10 do
        n[j] = tonumber(t[i + j])
        if not n[j] then return nil end
    end
    local flags = math.tointeger(n[10]) or 0
    return {
        p = ue.vec(n[0], n[1], n[2]),
        rot = ue.quat2rot(n[3], n[4], n[5], n[6]),
        v = ue.vec(n[7], n[8], n[9]),
        held = flags & FLAG_HELD ~= 0,
        rest = flags & FLAG_REST ~= 0,
        destroyed = flags & FLAG_DESTROYED ~= 0,
    }
end

-- ------------------------------------------------------------------ public API

-- Spawn catalog item i in front of the local player (works offline too). Used by main.lua's self-test.
function M.spawnLocal(i)
    local item = M.catalog[i]
    local pawn = ue.pawn()
    if not (item and pawn) then return nil end
    local ok, loc, yaw = pcall(function()
        local cam = pawn.VRCameraComponent
        local h, y = cam:K2_GetComponentLocation(), cam:K2_GetComponentRotation().Yaw
        local r = math.rad(y)
        return ue.vec(h.X + math.cos(r) * 55, h.Y + math.sin(r) * 55, h.Z - 35), y
    end)
    if not ok then return nil end
    local cls = loadClass(item[2])
    if not cls then ue.log("item class not found: " .. item[2]) return nil end
    local a = spawnQuiet(cls, loc, { Pitch = 0, Yaw = yaw + 90, Roll = 0 })
    if not a then return nil end
    ue.log("spawned " .. item[1])
    if inSession() then
        local aok, err = pcall(adopt, a, true)
        if not aok then logErr("adopt", err) end
    end
    return a
end

-- Remove the items this player spawned (everyone loses them).
function M.clearMine()
    local n = 0
    for _, e in pairs(M.byId) do
        if e.mine and not locked(e, os.clock()) then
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
        if (e.kind == 0 or e.proxy) and not (keepMine and e.mine) then ue.destroy(e.actor)
        elseif ue.valid(e.actor) and e.physOff then e.follow = nil setPhysics(e, true) end
        unregister(e)
    end
    pending, waiting, noAdopt = {}, {}, {}
    M.gone = {}
    readySince = nil
    local w = worldsync()
    if w then pcall(w.reset) end
end

-- A map object was destroyed/broken on another machine (Destroyed flag): do the same here.
local function remoteDestroyed(id, kind, ref, s, creator, now)
    if kind ~= 1 or M.gone[id] then return end
    M.gone[id] = true
    local e = M.byId[id]
    if e then
        unregister(e)
        if ue.valid(e.actor) then pcall(M.destroyHook, e.actor, s.p) end
        waiting[id] = nil
        return
    end
    waiting[id] = { id = id, creator = creator, kind = 1, ref = ref, p = s.p, rot = s.rot, v = s.v,
                    rest = true, at = now, since = now, destroyed = true }
end

-- Start streaming a map-placed actor that is moving here (called by worldsync). Returns the entry.
function M.trackLevel(a)
    if not inSession() or not ue.valid(a) then return nil end
    local k = key(a)
    if not k then return nil end
    local e = M.byActor[k]
    if e then return e end
    if noAdopt[k] and os.clock() < noAdopt[k] then return nil end
    local n = 0
    for _, x in pairs(M.byId) do if x.kind == 1 then n = n + 1 end end
    if n >= MAX_LEVEL then return nil end
    local ok, r = pcall(adopt, a, false, true)
    if not ok then logErr("trackLevel", r) r = nil end
    if not r then noAdopt[k] = os.clock() + 10 end
    return r
end

-- We moved a tracked map object that was at rest here: take control again and stream it.
function M.claim(e)
    if locked(e, os.clock()) then return end
    if e.follow then e.follow = nil setPhysics(e, true) end
    e.localAuth = true
    e.still = 0
    e.lastSent = 0
end

-- A map object was destroyed/broken here. Everyone else destroys their copy; late joiners learn it from the
-- sidecar's record (the Destroyed flag rides in the ordinary state flags).
function M.reportDestroyed(ref, p, rot)
    local id = levelId(ref)
    if M.gone[id] then return end
    M.gone[id] = true
    local e = M.byId[id]
    if e then unregister(e) end
    if not inSession() then return end
    local qx, qy, qz, qw = ue.rot2quat(rot or { Pitch = 0, Yaw = 0, Roll = 0 })
    net.send(string.format("OA %d 1 %s %s", id, net.enc(ref),
        stateArgs(p, { qx, qy, qz, qw }, ue.vec(0, 0, 0), FLAG_REST | FLAG_DESTROYED)))
end

function M.refOf(a)
    local n, w = shortName(a), worldName(a)
    if n and w ~= "?" then return w .. ":" .. n end
end

M.isPlacedInMap, M.keyOf, M.shortName, M.worldName, M.classPath = placedInMap, key, shortName, worldName, classPath

-- E OBJ id creator kind ref authority <state>
function M.onAnnounce(t)
    local id, creator, kind = tonumber(t[3]), tonumber(t[4]), tonumber(t[5])
    local ref = t[6] and net.dec(t[6])
    local s = parseState(t, 8)
    if not (id and kind and ref and ref ~= "" and s) then return end
    local now = os.clock()
    if s.destroyed then remoteDestroyed(id, kind, ref, s, creator, now) return end
    if M.gone[id] then return end
    local e = M.byId[id]
    if e and ue.valid(e.actor) then
        -- Someone else took an item we already track (e.g. a map item we both touched).
        if e.heldHere and not s.held then return end
        e.localAuth, e.heldHere = false, false
        if not e.follow then setPhysics(e, false) end
        e.follow = { p = s.p, rot = s.rot, v = s.v, at = now, rest = s.rest, held = s.held }
        return
    end
    if e then unregister(e) end
    -- Created from tick once this map is loaded, so items never land on a level that isn't there yet.
    waiting[id] = { id = id, creator = creator, kind = kind, ref = ref, p = s.p, rot = s.rot, v = s.v,
                    rest = s.rest, held = s.held, at = now, since = now }
end

function M.onDestroy(t)
    local id = tonumber(t[3])
    if not id then return end
    waiting[id] = nil
    local e = M.byId[id]
    if not e then return end
    if e.kind == 0 or e.proxy then ue.destroy(e.actor)
    elseif ue.valid(e.actor) and e.physOff then e.follow = nil setPhysics(e, true) end
    unregister(e)
end

-- O id authority <state>: newest transform from whoever controls the item.
function M.onState(t)
    local id = tonumber(t[2])
    local s = id and parseState(t, 4)
    if not s then return end
    local now = os.clock()
    if M.gone[id] then return end
    local w = waiting[id]
    if s.destroyed then
        if w then waiting[id] = nil remoteDestroyed(id, w.kind, w.ref, s, w.creator, now)
        elseif M.byId[id] then remoteDestroyed(id, 1, M.byId[id].ref, s, nil, now) end
        return
    end
    if w then
        w.p, w.rot, w.v, w.rest, w.at = s.p, s.rot, s.v, s.rest, now
        w.held = s.held
        w.dormant = false                                      -- a lost copy is wanted again
        return
    end
    local e = M.byId[id]
    if not e or not ue.valid(e.actor) then return end
    -- Host-confirmed holds override prediction, even on the host's own headset.
    if e.heldHere and not s.held then return end
    e.localAuth, e.heldHere = false, false
    if not e.follow then setPhysics(e, false) end
    e.follow = e.follow or {}
    local f = e.follow
    f.held = s.held
    f.p, f.rot, f.v, f.at, f.rest = s.p, s.rot, s.v, now, s.rest
end

local menuHooked, hookTries = {}, {}
local nextHookTry = 0
local function tryMenuHooks(now)
    nextHookTry = now + 10
    for _, path in ipairs(MENU_FNS) do
        if not menuHooked[path] then
            local okF, fn = pcall(StaticFindObject, path)
            if okF and ue.valid(fn) then                       -- the widget blueprint is loaded: hook it once
                local ok, err = pcall(RegisterHook, path, function() menuAt = os.clock() end)
                hookTries[path] = (hookTries[path] or 0) + 1
                -- Retry a failed hook a few times (the widget may not be fully set up yet); log the real reason.
                if ok or hookTries[path] >= 4 then menuHooked[path] = true end
                ue.log((ok and "hooked " or ("couldn't hook (try " .. hookTries[path] .. "): " .. tostring(err) .. " ")) .. path:match("([^/]+)$"))
            end
        end
    end
end

function M.installHooks()
    local ok, err = pcall(function()
        NotifyOnNewObject(BASE, function(obj)
            if not M.spawningProxy then pending[#pending + 1] = { obj = obj, at = os.clock() } end
        end)
    end)
    ue.log(ok and "item spawn hook installed" or ("item spawn hook failed: " .. tostring(err)))
    tryMenuHooks(os.clock())
end

-- A new SimpleWeaponBase actor: share it if this player made it (game weapon menu), skip map/spawner items.
local function considerNew(p, now)
    local a = p.obj
    if not ue.valid(a) or isTemplate(a) then return end
    local k = key(a)
    if not k or M.byActor[k] then return end
    if placedInMap(a) then return end                       -- streamed in with a level
    local wn = worldName(a)
    if wn == "?" then return end                            -- not in a level (template / transient)
    local fromMenu = p.at >= menuAt and p.at - menuAt <= MENU_WINDOW
    if not fromMenu then
        if spawnMother(a) then return end                   -- map spawner / respawn: every client makes its own
        if p.at - lastLoadingAt < LOAD_GUARD or now - lastLoadingAt < LOAD_GUARD then return end
        if wn ~= persistentName() then return end
    end
    adopt(a, true)
end

local function updateEntry(id, e, now, dt, doSend, held, ctx)
    if not ue.valid(e.actor) then
        unregister(e)
        if e.kind == 0 and (e.mine or e.localAuth) then
            net.send("OD " .. id)                           -- broken bottle, exploded pipe bomb, cleared by the game
        elseif e.kind == 0 then
            -- Our copy of someone else's item was removed by the game here; bring it back if they keep moving it.
            local f = e.follow or {}
            waiting[id] = { id = id, creator = e.creator, kind = 0, ref = e.ref, p = f.p or ue.vec(0, 0, 0),
                            rot = f.rot or { Pitch = 0, Yaw = 0, Roll = 0 }, v = ue.vec(0, 0, 0),
                            at = now, since = now, dormant = true, notBefore = now + 2 }
        end
        return
    end
    if e.localAuth then
        local wasHeld = e.heldHere == true
        e.heldHere = held[e.key] ~= nil
        local changed = wasHeld ~= e.heldHere
        if changed then doSend = true end
        if doSend and not changed and e.kind == 1 and not e.heldHere then
            -- Map objects that are merely rolling around: ~15 Hz each, and a cap per round.
            if e.lastSent > 0 and now - e.lastSent < LEVEL_INTERVAL then doSend = false
            elseif ctx.levelBudget <= 0 then doSend = false
            else ctx.levelBudget = ctx.levelBudget - 1 end
        end
        if doSend then
            local p, q, v = readState(e.actor)
            local speed = math.sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z)
            local since = e.lastSent > 0 and (now - e.lastSent) or 0
            if e.heldHere or speed > REST_SPEED then e.still = 0 else e.still = e.still + since end
            local rest = not e.heldHere and e.still >= REST_TIME
            net.send(string.format("OS %d %s", id, stateArgs(p, q, v, (e.heldHere and 1 or 0) | (rest and 2 or 0))))
            e.lastSent = now
            if rest then e.localAuth = false end             -- settled: stop streaming, anyone may take it
        end
    elseif e.follow then
        local f = e.follow
        local age = now - f.at
        if f.rest or age > STALE then
            release(e, f)
        else
            keepKinematic(e, now)
            -- Ease toward the newest transform, extrapolating a little with its velocity.
            local lead = math.min(age, 0.1)
            local tx, ty, tz = f.p.X + f.v.X * lead, f.p.Y + f.v.Y * lead, f.p.Z + f.v.Z * lead
            local cur = e.actor:K2_GetActorLocation()
            local dx, dy, dz = tx - cur.X, ty - cur.Y, tz - cur.Z
            if dx * dx + dy * dy + dz * dz > SNAP_DIST * SNAP_DIST then
                e.actor:K2_SetActorLocationAndRotation(ue.vec(tx, ty, tz), f.rot, false, {}, true)
            else
                local k = 1 - math.exp(-(f.held and 55 or FOLLOW_RATE) * dt)
                local loc = ue.vec(cur.X + dx * k, cur.Y + dy * k, cur.Z + dz * k)
                local rot = ue.math():RLerp(e.actor:K2_GetActorRotation(), f.rot, k, true)
                e.actor:K2_SetActorLocationAndRotation(loc, rot, false, {}, true)
            end
        end
    end
end

local lastSend = 0
function M.tick(active)
    local now = os.clock()
    local dt = lastTick and math.min(math.max(now - lastTick, 0), 0.1) or 0
    lastTick = now
    if maps.loading() then lastLoadingAt = now end
    if now >= nextHookTry then pcall(tryMenuHooks, now) end
    if not inSession() or not active then
        pending = {} readySince = nil
        M.gone = {}
        local w = worldsync()
        if w then pcall(w.reset) end
        return
    end
    readySince = readySince or now

    -- Items this player spawned with the game's menu are shared.
    if #pending > 0 then
        local list = pending
        pending = {}
        for _, p in ipairs(list) do
            if now - p.at < NEW_ITEM_DELAY then pending[#pending + 1] = p
            else
                local ok, err = pcall(considerNew, p, now)
                if not ok then logErr("new item", err) end
            end
        end
    end

    -- Announced items we haven't made yet (a few per frame; only once this map has settled).
    if now - readySince >= READY_DELAY and next(waiting) then
        local budget = SPAWNS_PER_TICK
        for id, w in pairs(waiting) do
            if budget <= 0 then break end
            if not w.dormant and now >= (w.notBefore or 0) then
                budget = budget - 1
                local ok, done = pcall(create, w, now)
                if not ok then logErr("create", done) waiting[id] = nil
                elseif done then waiting[id] = nil
                else w.notBefore = now + 1 end
            end
        end
    end

    -- Picking something up makes us its controller.
    local held = heldActors(now)
    for k, a in pairs(held) do
        local e = M.byActor[k]
        if not e and not (noAdopt[k] and now < noAdopt[k]) then
            local ok, r = pcall(adopt, a, false)         -- weapons, spawned props and map props alike
            if ok then e = r else logErr("adopt", r) end
            if not e then noAdopt[k] = now + 5 end
        end
        if e then
            e.localAuth = true
            if e.follow then e.follow = nil setPhysics(e, true) end
            e.still = 0
        end
    end

    local doSend = now - lastSend >= SEND_INTERVAL
    if doSend then lastSend = now end
    local ctx = { levelBudget = LEVEL_BUDGET }
    for id, e in pairs(M.byId) do
        local ok, err = pcall(updateEntry, id, e, now, dt, doSend, held, ctx)
        if not ok then logErr("update", err) end
    end

    local ws = worldsync()
    if ws then
        local ok, err = pcall(ws.tick, now, dt)
        if not ok then logErr("worldsync", err) end
    end
end

-- Weapon held in a hand (for combat): returns actor or nil.
function M.heldWeapon(handProp)
    local pawn = ue.pawn()
    if not pawn then return nil end
    local a
    pcall(function() a = pawn[handProp]["Grabbed Actor"] end)
    if isItem(a) then
        local e = M.byActor[key(a)]
        if not locked(e, os.clock()) then return a end
    end
end

function M.count()
    local n, mine = 0, 0
    for _, e in pairs(M.byId) do n = n + 1 if e.mine then mine = mine + 1 end end
    return n, mine
end

return M
