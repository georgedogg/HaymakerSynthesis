-- Shared AI enemies (host-authoritative).
--
-- The game's bots (BP_Enemy_C <- native EnemyBase <- AdvancedCharacter) are single-player Blueprints: every player used
-- to get their own. In a session the HOST's enemies are the real ones and everyone else sees puppets of them:
--
--   Host    finds live enemies (GameInstance "Combatant List"/"Dead Bodies", a NotifyOnNewObject hook on EnemyBase and a
--           slow FindAllOf safety net), announces each (EA), streams its actor transform + 17 bone world transforms at
--           ~15 Hz (EP, from SkeletalMeshComponent:GetSocketTransform), reports health/posture (ES) and despawns (ED).
--           Hits that clients claim on puppets come back as "E EHIT" and are applied to the REAL enemy through its own
--           Blueprint function "Take Damage " (+ Stun / an impulse on the hit bone). Enemy fists that reach a remote
--           player's body are reported to the sidecar (EH), which validates and broadcasts normal damage events.
--   Client  destroys every local BP_Enemy_C, zeroes the game's fighter counts (BPO_Settings SetNumberOfEnemies/Friends,
--           like mma.lua; the player's own values are restored afterwards, also after a crash) and builds a puppet per
--           host enemy: an Actor with PoseableMeshComponents using the enemy's skeletal meshes, posed bone by bone from
--           the stream (the sidecar interpolates; "EN" lines arrive ~25/s). Fist/weapon strikes on a puppet become "EC"
--           claims to the host.
--
--   Targeting  enemies pick their target through BP_Enemy "Target's AI Target" (a BP_AITarget_C actor; the player pawn has one
--           in "AI Target"). On the host each remote player gets an invisible BP_AITarget_C proxy at their position and
--           an enemy that is closer to a remote player than to the host's pawn is pointed at that proxy; when its fist
--           reaches the remote avatar the sidecar applies normal host-authoritative damage (attacker 255 = enemy).
--   Telegraph  the "attack preview" is BP_GhostPoseManager's pooled BP_GhostPoseDebug1_C actors (GhostMeshBase with a
--           SkeletalMeshComponent). Visible ones are streamed exactly like enemies (kind 1) and drawn as puppets with the
--           same mesh/material assets, so clients see the same preview where the host's NPC is about to strike.
--   Bodies  knocked-out/dead enemies keep streaming at 5 Hz while they move, then stop once at rest; the last pose stays on
--           clients until the host's game deletes the body (Clear Bodies / Kill all), which sends ED.
--
-- Wiring (see the notes in the task report): net.lua forwards "EN" lines to M.onPose, main.lua registers the E events
-- and calls M.tick / M.detect.
local ue = require("ue")
local net = require("net")
local M = {}

-- Bone table: index = the byte on the wire (Core/Enemies.cs EnemyBones.Names). Parents come first.
local BONES = {
    "pelvis", "spine_01", "spine_02", "spine_03", "head",
    "upperarm_l", "lowerarm_l", "hand_l", "upperarm_r", "lowerarm_r", "hand_r",
    "thigh_l", "calf_l", "foot_l", "thigh_r", "calf_r", "foot_r",
}
local HAND_L, HAND_R = 7, 10      -- indices into BONES
-- Limb capsules used to hit-test puppets: { boneA, boneB, radius cm, zone (0 head,1 torso,2 arm,3 leg) }
local SEGMENTS = {
    { 0, 1, 20, 1 }, { 1, 2, 20, 1 }, { 2, 3, 19, 1 }, { 3, 4, 11, 0 },
    { 5, 6, 8, 2 }, { 6, 7, 7, 2 }, { 8, 9, 8, 2 }, { 9, 10, 7, 2 },
    { 11, 12, 10, 3 }, { 12, 13, 8, 3 }, { 14, 15, 10, 3 }, { 15, 16, 8, 3 },
}
local HEAD_R = 14                 -- head sphere around bone "head"

local ENEMY_SHORT = "BP_Enemy_C"                         -- FindAllOf class name
local ENEMY_NATIVE = "/Script/Haymaker.EnemyBase"        -- hook class (always loaded)
local ACTOR_CLASS = "/Script/Engine.Actor"
local POSEABLE_CLASS = "/Script/Engine.PoseableMeshComponent"
local SMA_CLASS = "/Script/Engine.StaticMeshActor"
local CYL = "/Engine/BasicShapes/Cylinder.Cylinder"
local SHAPE_MAT = "/Engine/BasicShapes/BasicShapeMaterial.BasicShapeMaterial"

local GHOST_MGR_ARRAY = "AllocatedGhostPoses"   -- BP_GhostPoseManager_C, reached via GameInstance "Ghost Pose Manager"
local AITARGET_CLASS = "/Game/BP_AITarget.BP_AITarget_C"
local RETARGET_INTERVAL = 0.4
local RETARGET_MARGIN = 35      -- current target keeps a small advantage to prevent rapid switching
local BODY_INTERVAL = 0.2       -- s between pose packets of a moving body
local BODY_REST_CM = 1.0        -- max bone movement between samples that counts as at rest
local BODY_REST_SAMPLES = 3
local BODY_WATCH = 1.0          -- s between looks at a resting body
local BODY_REFRESH = 4.0        -- s between repeat sends of a resting body (lost-packet insurance)
local STREAM_INTERVAL = 1 / 15    -- s between pose packets per enemy
local STREAMS_PER_TICK = 3
local STATE_INTERVAL = 0.25
local LIST_SCAN = 1.0             -- s between looks at the GameInstance combatant lists
local DEEP_SCAN = 10.0            -- s between FindAllOf sweeps (walks every UObject: keep rare)
local DEEP_SCAN_HOOKED = 45.0     -- once the spawn hook is in, FindAllOf is only a safety net
local NEW_DELAY = 0.5             -- s after construction before a new enemy is inspected / (client) removed
local MAX_ENEMIES = 60

-- Host-side tuning (cm, cm/s)
local STRIKE_MIN_SPEED = 250
local STRIKE_REACH = 14           -- cm beyond the remote avatar's head/torso radius
local AVATAR_HEAD_R, AVATAR_TORSO_R, AVATAR_TORSO_H = 12, 18, 55   -- avatars.lua values
local IMPULSE_SCALE = 0.5         -- of the host's impulse (kg*cm/s) applied to the hit bone
local DAMAGE_PER_MAXHP = 1 / 100  -- host damage is on a 100 hp player scale; enemies scale by their Max Health

-- Client-side tuning
local MIN_CLAIM_SPEED = 200
local CLAIM_COOLDOWN = 0.25
local CLAIM_REACH = 7
local FAR_SKIP = 2500             -- cm: puppets farther than this from the camera only move as a whole
local FAR_HZ = 10                 -- whole-actor moves per second for far puppets
local FAR_BONES_EVERY = 6         -- ... and a full bone update every this many of those

local errCount = 0
local function logErr(what, err)
    errCount = errCount + 1
    if errCount < 25 or errCount % 200 == 0 then ue.log("enemies " .. what .. ": " .. tostring(err)) end
end

local lastLog = {}
local function logRL(k, msg, interval)
    local now = os.clock()
    if (lastLog[k] or -1e9) + (interval or 5) > now then return end
    lastLog[k] = now
    ue.log(msg)
end

-- ------------------------------------------------------------------ small helpers

local function prop(o, name)
    local ok, v = pcall(function() return o[name] end)
    if ok then return v end
end

local function key(a)
    local ok, k = pcall(function() return a:GetFullName() end)
    if ok then return k end
end

local function isTemplate(a)
    local ok, n = pcall(function() return a:GetFName():ToString() end)
    return not ok or n == nil or n:find("^Default__") ~= nil
end

local function pathOf(o)
    if not ue.valid(o) then return "" end
    local ok, p = pcall(function() return o:GetFullName() end)
    if ok and p then return (p:gsub("^%S+%s+", "")) end
    return ""
end

-- "/Game/A/B/SK_X.SK_X" -> "/Game/A/B/SK_X" (the object name repeats the package name, so drop it on the wire)
local function pack(p)
    local pkg, name = p:match("^(.-)%.([^./]+)$")
    if pkg and pkg:match("([^/]+)$") == name then return pkg end
    return p
end
local function unpack_(p)
    if p == "" or p:find(".", 1, true) then return p end
    local name = p:match("([^/]+)$")
    return name and (p .. "." .. name) or p
end

local function finite(x) return type(x) == "number" and x == x and x ~= math.huge and x ~= -math.huge end

local function inSession() return net.state == "host" or net.state == "client" end

local function enemyActorList(arr, out)
    if arr == nil then return end
    pcall(function()
        arr:ForEach(function(_, v)
            local a = v:get()
            if ue.valid(a) and not isTemplate(a) then out[#out + 1] = a end
        end)
    end)
end

-- Every live enemy actor, cheaply: the GameInstance keeps them in two lists.
local function listEnemies()
    local out = {}
    local gi = ue.gi()
    if ue.valid(gi) then
        enemyActorList(prop(gi, "Combatant List"), out)
        enemyActorList(prop(gi, "Dead Bodies"), out)
    end
    return out
end

-- Visible attack-preview ghost actors (BP_GhostPoseManager.AllocatedGhostPoses; pooled ones are hidden).
local function listGhosts()
    local out = {}
    local gi = ue.gi()
    if not ue.valid(gi) then return out end
    local mgr = prop(gi, "Ghost Pose Manager")
    if not ue.valid(mgr) then return out end
    local arr = prop(mgr, GHOST_MGR_ARRAY)
    local tmp = {}
    enemyActorList(arr, tmp)
    for _, g in ipairs(tmp) do
        local h = prop(g, "bHidden")
        if not (h == true or h == 1) then out[#out + 1] = g end
    end
    return out
end

local function deepScan()
    local out = {}
    local ok, list = pcall(FindAllOf, ENEMY_SHORT)
    if ok and list then
        for _, a in pairs(list) do
            if ue.valid(a) and not isTemplate(a) then out[#out + 1] = a end
        end
    end
    return out
end

-- New-object hook: constructed enemies are queued and looked at NEW_DELAY later.
local fresh = {}
local hookTry, hooked = 0, false
local function tryHook(now)
    if hooked or now < hookTry then return end
    hookTry = now + 10
    local ok, err = pcall(function()
        NotifyOnNewObject(ENEMY_NATIVE, function(obj) fresh[#fresh + 1] = { obj = obj, at = os.clock() } end)
    end)
    hooked = ok
    ue.log(ok and "enemy spawn hook installed" or ("enemy spawn hook failed: " .. tostring(err)))
end

local function deepInterval() return hooked and DEEP_SCAN_HOOKED or DEEP_SCAN end

local function drainFresh(now, out)
    if #fresh == 0 then return end
    local keep = {}
    for _, f in ipairs(fresh) do
        if now - f.at < NEW_DELAY then keep[#keep + 1] = f
        elseif ue.valid(f.obj) and not isTemplate(f.obj) then out[#out + 1] = f.obj end
    end
    fresh = keep
end

-- ------------------------------------------------------------------ the game's AI fighter counts (clients)
-- Same mechanism as mma.lua (BPO_Settings.SetNumberOfEnemies/Friends, values in BP_PersistentSaveGame); a separate
-- restore file so the two never overwrite each other.
local RESTORE = (MOD_DIR or "") .. "enemy_ai_restore.txt"
local savedCounts = nil

local function settingsObj()
    local gi = ue.gi()
    if not ue.valid(gi) then return nil end
    local s = prop(gi, "Settings")
    return ue.valid(s) and s or nil
end

local function setCounts(e, f)
    local s = settingsObj()
    if not s then return false end
    return pcall(function() s:SetNumberOfEnemies(e) s:SetNumberOfFriends(f) end)
end

local function readCounts()
    local s = settingsObj()
    if not s then return nil end
    local e, f
    local ok = pcall(function()
        local save = s.PersistentSaveGame
        e, f = save["Number of Enemies"], save["Number of Friends"]
    end)
    if ok and type(e) == "number" and type(f) == "number" then return e, f end
end

-- Returns true once there is nothing left to restore (retried until the settings object exists).
function M.restoreAfterCrash()
    local fh = io.open(RESTORE, "r")
    if not fh then return true end
    local e, f = fh:read("n", "n")
    fh:close()
    if not (e and f) then os.remove(RESTORE) return true end
    if setCounts(e, f) then
        os.remove(RESTORE)
        ue.log(string.format("enemies: restored the game's fighter counts (%d enemies, %d friends) from an earlier session", e, f))
        return true
    end
    return false
end

local function applyCounts(wantOff)
    if wantOff and not savedCounts then
        local e, f = readCounts()
        if not e then return end
        if e == 0 and f == 0 then savedCounts = { 0, 0 } return end   -- nothing to turn off (and mma may have done it)
        savedCounts = { e, f }
        local fh = io.open(RESTORE, "w")
        if fh then fh:write(e, " ", f) fh:close() end
        ue.log(string.format("enemies: local AI fighters off while joined (was %d enemies, %d friends)%s", e, f, setCounts(0, 0) and "" or " - FAILED"))
    elseif not wantOff and savedCounts then
        if savedCounts[1] == 0 and savedCounts[2] == 0 then savedCounts = nil return end
        if setCounts(savedCounts[1], savedCounts[2]) then
            ue.log(string.format("enemies: local AI fighters restored (%d enemies, %d friends)", savedCounts[1], savedCounts[2]))
            os.remove(RESTORE)
            savedCounts = nil
        end
    end
end

-- ================================================================== HOST

local H = { byId = {}, byKey = {}, nextId = 1, nextList = 0, nextDeep = 0, nextGhost = 0, nextRetarget = 0, proxies = {} }
local restoredCheck, restoreRetryAt = false, 0

local function allocId()
    for _ = 1, 65535 do
        local id = H.nextId
        H.nextId = H.nextId % 65535 + 1
        if not H.byId[id] then return id end
    end
end

local boneNames = {}
local function bname(i)
    local n = boneNames[i]
    if not n then n = FName(BONES[i + 1]) boneNames[i] = n end
    return n
end

-- EHmkrPosture (native): OnFeet 0, Pushed 1, HalfDowned 2, GettingUp 3, Tumbling 4, OnGround 5, Unconscious 6, Dead 7
-- wire Posture: Standing 0, Stunned 1, Ragdoll 2, Down 3, Dead 4
local function readState(a)
    local hp = tonumber(prop(a, "Health"))
    local max = tonumber(prop(a, "Max Health"))
    if not finite(max) or max <= 0 then max = 100 end
    if not finite(hp) then hp = max end
    local alive, conscious, stunned = prop(a, "Is alive"), prop(a, "is conscious"), prop(a, "Is Stunned")
    local np = tonumber(prop(a, "NativePosture"))
    local posture = 0
    if alive == false or np == 7 then posture = 4
    elseif conscious == false or np == 6 then posture = 3
    elseif np == 4 or np == 5 then posture = 2
    elseif stunned == true or np == 1 or np == 2 or np == 3 then posture = 1 end
    return hp, max, posture
end

local function readMesh(a, ghost)
    local m = prop(a, ghost and "SkeletalMeshComponent" or "Mesh")
    return ue.valid(m) and m or nil
end

local function meshAsset(comp)
    if not ue.valid(comp) then return "" end
    local ok, p = pcall(function() return pathOf(comp.SkeletalMesh) end)
    return ok and p or ""
end

-- Base material asset of a (possibly dynamic) material instance, by walking up Parent until a real asset path.
local function matPath(m)
    for _ = 1, 5 do
        if not ue.valid(m) then return "" end
        local p = pathOf(m)
        if p ~= "" and not p:find("/Engine/Transient", 1, true) and not p:find("^/Temp/") then return p end
        m = prop(m, "Parent")
    end
    return ""
end

local function describe(a, mesh)
    local scale = 1
    pcall(function() local s = mesh:K2_GetComponentScale() if finite(s.X) and s.X > 0.1 then scale = s.X end end)
    local mats, n = {}, 0
    pcall(function() n = math.min(mesh:GetNumMaterials(), 12) end)
    for i = 0, n - 1 do
        local ok, p = pcall(function() return matPath(mesh:GetMaterial(i)) end)
        mats[#mats + 1] = ok and p and pack(p) or ""
    end
    local cls = ""
    pcall(function() cls = pathOf(a:GetClass()) end)
    local team = tonumber(prop(a, "Team")) or 0
    return { class = cls, body = pack(meshAsset(mesh)), head = pack(meshAsset(prop(a, "HeadMesh"))),
             hair = pack(meshAsset(prop(a, "HairMesh"))), mats = table.concat(mats, ";"), team = team, scale = scale }
end

local function hostAdopt(a, ghost)
    local k = key(a)
    if not k or H.byKey[k] then return end
    local mesh = readMesh(a, ghost)
    if not mesh then return end
    if H.count and H.count >= MAX_ENEMIES then return end
    local id = allocId()
    if not id then return end
    local d = describe(a, mesh)
    local hp, max, posture = 1, 1, 0
    if not ghost then hp, max, posture = readState(a) end
    local e = { id = id, ghost = ghost, actor = a, mesh = mesh, key = k, nextStream = 0, nextState = 0, hp = hp, max = max, posture = posture,
                prev = nil }
    H.byId[id], H.byKey[k] = e, k and e
    H.count = (H.count or 0) + 1
    net.send(string.format("EA %d %s %s %s %s %s %d %.3f %.1f %.1f %d %d", id, net.enc(d.class), net.enc(d.body), net.enc(d.head),
        net.enc(d.hair), net.enc(d.mats), d.team, d.scale, max, hp, posture, ghost and 1 or 0))
    if not ghost then ue.log(string.format("enemies: sharing %s #%d (%s) body=%s", ghost and "attack preview" or "enemy", id, d.class:match("([^/]+)$") or "?", d.body ~= "" and d.body:match("([^/]+)$") or "none")) end
end

local function hostDrop(e, tell)
    H.byId[e.id] = nil
    H.byKey[e.key] = nil
    H.count = math.max(0, (H.count or 1) - 1)
    if tell then net.send("ED " .. e.id) end
end

-- Pose line: EP id posture root(3) rootquat(4) n { idx pos(3) quat(4) }*
local function streamPose(e, now)
    local a, mesh = e.actor, e.mesh
    local loc = a:K2_GetActorLocation()
    local rot = a:K2_GetActorRotation()
    if not (loc and finite(loc.X) and finite(loc.Y) and finite(loc.Z)) then return end
    local qx, qy, qz, qw = ue.rot2quat(rot)
    local parts, n = {}, 0
    local cur = {}
    for i = 0, #BONES - 1 do
        local ok, x, y, z, rx, ry, rz, rw = pcall(function()
            local t = mesh:GetSocketTransform(bname(i), 0)             -- ERelativeTransformSpace::RTS_World
            return t.Translation.X, t.Translation.Y, t.Translation.Z, t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W
        end)
        if ok and finite(x) and finite(y) and finite(z) and finite(rx) and finite(rw) then
            n = n + 1
            parts[n] = string.format("%d %.1f %.1f %.1f %.4f %.4f %.4f %.4f", i, x, y, z, rx, ry, rz, rw)
            cur[i] = { X = x, Y = y, Z = z }
        end
    end
    if n == 0 then return end
    if not e.ghost then
        local hp, max, posture = readState(a)
        e.hp, e.max, e.posture = hp, max, posture
    end
    local posture = e.posture
    -- Bodies: stop streaming once nothing moves (the last pose stays on clients), watch for movement slowly.
    local still = false
    if e.lastBones then
        still = true
        for i, c in pairs(cur) do
            local o = e.lastBones[i]
            if not o or math.abs(c.X - o.X) > BODY_REST_CM or math.abs(c.Y - o.Y) > BODY_REST_CM or math.abs(c.Z - o.Z) > BODY_REST_CM then still = false break end
        end
    end
    e.lastBones = cur
    if posture >= 3 and not e.ghost then
        e.rest = still and (e.rest or 0) + 1 or 0
        if e.rest >= BODY_REST_SAMPLES then
            e.resting = true
            if now - (e.lastSent or -1e9) < BODY_REFRESH then return cur, true end   -- unchanged: nothing to send
        else e.resting = false end
    else e.rest, e.resting = 0, false end
    e.lastSent = now
    net.send(string.format("EP %d %d %.1f %.1f %.1f %.4f %.4f %.4f %.4f %d %s", e.id, posture, loc.X, loc.Y, loc.Z, qx, qy, qz, qw, n,
        table.concat(parts, " ")))
    return cur
end

-- An enemy fist that is moving fast and sits inside a remote player's head/torso volume hurts that player. The sidecar
-- re-checks everything against the poses it holds; this only keeps the traffic down.
local function distSeg2(p, a, b)
    local abx, aby, abz = b.X - a.X, b.Y - a.Y, b.Z - a.Z
    local t = ((p.X - a.X) * abx + (p.Y - a.Y) * aby + (p.Z - a.Z) * abz) / math.max(abx * abx + aby * aby + abz * abz, 1e-6)
    t = math.max(0, math.min(1, t))
    local dx, dy, dz = p.X - (a.X + abx * t), p.Y - (a.Y + aby * t), p.Z - (a.Z + abz * t)
    return dx * dx + dy * dy + dz * dz
end

local function checkStrikes(e, cur, now)
    local prev = e.prev
    e.prev = { t = now, p = cur }
    if not prev or e.posture >= 3 then return end                       -- downed or dead enemies don't punch
    local dt = now - prev.t
    if dt <= 0.01 or dt > 0.3 then return end
    for limb, bi in pairs({ [0] = HAND_L, [1] = HAND_R }) do
        local c, p = cur[bi], prev.p[bi]
        if c and p then
            local vx, vy, vz = (c.X - p.X) / dt, (c.Y - p.Y) / dt, (c.Z - p.Z) / dt
            if vx * vx + vy * vy + vz * vz >= STRIKE_MIN_SPEED * STRIKE_MIN_SPEED then
                for rid, rp in pairs(net.remotes) do
                    local pose = rp.pose
                    if pose and rid ~= net.localId and rp.posture ~= 4 and pose[5] and pose[7] then
                        local head = { X = pose[5], Y = pose[6], Z = pose[7] }
                        local top = { X = head.X, Y = head.Y, Z = head.Z - 18 }
                        local bot = { X = head.X, Y = head.Y, Z = head.Z - 18 - AVATAR_TORSO_H }
                        local rh, rt = AVATAR_HEAD_R + STRIKE_REACH, AVATAR_TORSO_R + STRIKE_REACH
                        local dh = (c.X - head.X) ^ 2 + (c.Y - head.Y) ^ 2 + (c.Z - head.Z) ^ 2
                        if dh <= rh * rh or distSeg2(c, top, bot) <= rt * rt then
                            net.send(string.format("EH %d %d %d %.1f %.1f %.1f %.0f %.0f %.0f", e.id, rid, limb, c.X, c.Y, c.Z, vx, vy, vz))
                        end
                    end
                end
            end
        end
    end
end

local retarget          -- defined below (needs the damage helpers' neighbours)

local function hostScan(now)
    local found = {}
    if now >= H.nextList then
        H.nextList = now + LIST_SCAN
        for _, a in ipairs(listEnemies()) do found[#found + 1] = a end
    end
    if now >= H.nextDeep then
        H.nextDeep = now + deepInterval()
        for _, a in ipairs(deepScan()) do found[#found + 1] = a end
    end
    drainFresh(now, found)
    for _, a in ipairs(found) do
        local ok, err = pcall(hostAdopt, a, false)
        if not ok then logErr("adopt", err) end
    end
    if now >= H.nextGhost then
        H.nextGhost = now + 0.1                         -- previews last well under a second: look often (the list is tiny)
        for _, g in ipairs(listGhosts()) do
            local ok, err = pcall(hostAdopt, g, true)
            if not ok then logErr("adopt ghost", err) end
        end
    end
end

local function hostTick(now)
    hostScan(now)
    local okT, errT = pcall(retarget, now)
    if not okT then logErr("retarget", errT) end
    -- Despawned bodies / map change: tell everyone.
    for id, e in pairs(H.byId) do
        local gone = not ue.valid(e.actor) or not ue.valid(e.mesh)
        if not gone and e.ghost then
            local h = prop(e.actor, "bHidden")
            gone = h == true or h == 1                       -- back in the pool: the preview ended
        end
        if gone then hostDrop(e, true) if not e.ghost then ue.log("enemies: enemy #" .. id .. " gone") end end
    end
    -- Stream the ones that are due, oldest first.
    local due = {}
    for _, e in pairs(H.byId) do if now >= e.nextStream then due[#due + 1] = e end end
    table.sort(due, function(x, y) return x.nextStream < y.nextStream end)
    for i = 1, math.min(#due, STREAMS_PER_TICK) do
        local e = due[i]
        e.nextStream = now + STREAM_INTERVAL
        if e.posture >= 3 and not e.ghost then e.nextStream = now + (e.resting and BODY_WATCH or BODY_INTERVAL) end
        local ok, cur, skipped = pcall(streamPose, e, now)
        if not ok then logErr("stream", cur) e.nextStream = now + 1
        elseif cur and not e.ghost and not skipped then
            local ok2, err = pcall(checkStrikes, e, cur, now)
            if not ok2 then logErr("strikes", err) end
        end
        if not e.ghost and (now >= e.nextState or e.posture ~= e.sentPosture) then
            e.nextState = now + STATE_INTERVAL
            if e.sentHp ~= e.hp or e.sentPosture ~= e.posture then
                e.sentHp, e.sentPosture = e.hp, e.posture
                net.send(string.format("ES %d %.1f %.1f %d", e.id, e.hp, e.max, e.posture))
            end
        end
    end
end

-- Remote players as AI targets. Each gets an invisible BP_AITarget_C proxy at their feet; an enemy nearer to a remote player
-- than to the host's pawn aims at that proxy (property "Target's AI Target"), otherwise it gets the pawn's own target back.
local aiTargetRetryAt = 0
local function proxyFor(rid)
    local p = H.proxies[rid]
    if ue.valid(p) then return p end
    -- ue.find loads the asset on a miss: don't retry that every retarget pass.
    if os.clock() < aiTargetRetryAt then return nil end
    local cls = ue.find(AITARGET_CLASS)
    if not cls then
        aiTargetRetryAt = os.clock() + 15
        logRL("aitarget", "enemies: " .. AITARGET_CLASS .. " not found; enemies keep targeting the host", 60)
        return nil
    end
    p = cls and ue.spawn(cls, { X = 0, Y = 0, Z = -100000 })
    if p then
        pcall(function() p:SetActorHiddenInGame(true) end)
        H.proxies[rid] = p
        ue.log("enemies: AI target proxy for player " .. rid)
    end
    return p
end

function retarget(now)
    if now < H.nextRetarget then return end
    H.nextRetarget = now + RETARGET_INTERVAL
    local pawn = ue.pawn()
    local hostLoc
    if pawn then pcall(function() hostLoc = pawn:K2_GetActorLocation() end) end
    local hostTarget = pawn and prop(pawn, "AI Target")
    -- keep each proxy on its player, drop proxies of players that left
    local targets = {}
    for rid, rp in pairs(net.remotes) do
        if rid ~= net.localId and rp.pose and rp.posture ~= 4 and rp.pose[1] then
            local p = proxyFor(rid)
            if p then
                pcall(function() p:K2_SetActorLocation({ X = rp.pose[1], Y = rp.pose[2], Z = rp.pose[3] }, false, {}, true) end)
                targets[#targets + 1] = { rid = rid, proxy = p, x = rp.pose[1], y = rp.pose[2] }
            end
        end
    end
    for rid, p in pairs(H.proxies) do
        local rp = net.remotes[rid]
        if not rp or rp.posture == 4 then ue.destroy(p) H.proxies[rid] = nil end
    end
    for _, e in pairs(H.byId) do
        if not e.ghost and e.posture < 3 and ue.valid(e.actor) then
            local loc
            pcall(function() loc = e.actor:K2_GetActorLocation() end)
            if loc then
                local best, bestD = nil, hostLoc and ((loc.X - hostLoc.X) ^ 2 + (loc.Y - hostLoc.Y) ^ 2) or math.huge
                bestD = math.sqrt(bestD) - (not e.targetRid and RETARGET_MARGIN or 0)
                for _, t in ipairs(targets) do
                    local d = math.sqrt((loc.X - t.x) ^ 2 + (loc.Y - t.y) ^ 2)
                    if t.rid == e.targetRid then d = d - RETARGET_MARGIN end
                    if d < bestD then best, bestD = t, d end
                end
                if best then
                    pcall(function() e.actor["Target's AI Target"] = best.proxy end)
                    if e.targetRid ~= best.rid then
                        e.targetRid = best.rid
                        ue.log(string.format("enemies: enemy #%d now targets player %d", e.id, best.rid))
                    end
                elseif e.targetRid then
                    e.targetRid = nil
                    if ue.valid(hostTarget) then pcall(function() e.actor["Target's AI Target"] = hostTarget end) end
                    ue.log(string.format("enemies: enemy #%d back on the host", e.id))
                end
            end
        end
    end
end

local function callTakeDamage(a, dmg, comp, instigator, weapon, isHand)
    local names = { "Take Damage ", "Take Damage" }                   -- the real name has a trailing space
    local lastErr
    for _, n in ipairs(names) do
        local ok, err = pcall(function()
            local f = a[n]
            -- Damage, other component, Instigator Actor, Cause, Player hand hit, Damage Event Weapon, Damage Event Thrown, Unconditionally Fatal
            f(a, dmg, comp, instigator, "HaymakerMP", isHand, weapon or "", false, false)
        end)
        if ok then return true end
        lastErr = err
    end
    logErr("Take Damage", lastErr)
    return false
end

-- E EHIT enemy attacker damage limb zone bone px py pz ix iy iz stun
function M.onHit(t)
    local id, attacker = tonumber(t[3]), tonumber(t[4])
    local dmg, limb, bone = tonumber(t[5]), tonumber(t[6]), tonumber(t[8])
    local point = { X = tonumber(t[9]), Y = tonumber(t[10]), Z = tonumber(t[11]) }
    local imp = { X = tonumber(t[12]), Y = tonumber(t[13]), Z = tonumber(t[14]) }
    local stun = tonumber(t[15]) or 0
    local e = id and H.byId[id]
    if not e or not ue.valid(e.actor) or not dmg then return end
    local a = e.actor
    local hp0, max = readState(a)
    local amount = dmg * max * DAMAGE_PER_MAXHP
    local pawn = ue.pawn()
    local comp
    if limb == 0 or limb == 1 then
        pcall(function() comp = pawn[limb == 0 and "HandLeft" or "HandRight"].RootComponent end)
        if not ue.valid(comp) then comp = nil end
    end
    local ok = callTakeDamage(a, amount, comp, ue.valid(pawn) and pawn or nil, limb == 5 and "HaymakerMP weapon" or "", limb ~= 5)
    if stun > 0 then
        pcall(function() a:Stun(stun, limb == 5, { X = imp.X * 0.01, Y = imp.Y * 0.01, Z = imp.Z * 0.01 }, false) end)
    end
    -- Physics shove on the bone that was hit (works while the body is simulated / physically animated).
    pcall(function()
        local bn = FName(BONES[(bone or 0) + 1] or "pelvis")
        e.mesh:AddImpulseAtLocation({ X = imp.X * IMPULSE_SCALE, Y = imp.Y * IMPULSE_SCALE, Z = imp.Z * IMPULSE_SCALE }, point, bn)
    end)
    ue.log(string.format("enemies: player %s hit enemy #%d for %.1f (hp %s -> %s)%s", tostring(attacker), id, amount, tostring(hp0),
        tostring(prop(a, "Health")), ok and "" or " (Take Damage failed)"))
end

-- ================================================================== CLIENT

local C = { info = {}, puppets = {}, pose = {}, nextSweep = 0, nextDeep = 0, nextCreate = {}, claimAt = {}, tips = {} }

local function unpackInfo(t)
    -- E ENEMY id class body head hair mats team scale maxhp hp posture kind
    return {
        id = tonumber(t[3]), class = net.dec(t[4]), body = unpack_(net.dec(t[5])), head = unpack_(net.dec(t[6])), hair = unpack_(net.dec(t[7])),
        mats = net.dec(t[8]), team = tonumber(t[9]) or 0, scale = tonumber(t[10]) or 1, max = tonumber(t[11]) or 100,
        hp = tonumber(t[12]) or 100, posture = tonumber(t[13]) or 0, kind = tonumber(t[14]) or 0,
    }
end

local ID_XF = { Rotation = { X = 0, Y = 0, Z = 0, W = 1 }, Translation = { X = 0, Y = 0, Z = 0 }, Scale3D = { X = 1, Y = 1, Z = 1 } }

local function addPoseable(actor, mesh)
    local comp
    local cls = ue.find(POSEABLE_CLASS, false)
    if not cls then error("class " .. POSEABLE_CLASS .. " not found") end
    comp = actor:AddComponentByClass(cls, false, ID_XF, false)
    if not ue.valid(comp) then error("AddComponentByClass returned nothing") end
    comp:SetSkeletalMesh(mesh, true)
    pcall(function() comp:SetCollisionEnabled(0) end)
    pcall(function() comp:SetGenerateOverlapEvents(false) end)
    pcall(function() comp:SetCastShadow(true) end)
    return comp
end

-- A solid placeholder when the body mesh or the poseable component can't be made: at least the enemy's position is shared.
local function createMarker(info, at)
    local cls, mesh = ue.find(SMA_CLASS), ue.find(CYL)
    if not (cls and mesh) then return nil end
    local a = ue.spawn(cls, at)
    if not a then return nil end
    pcall(function()
        local c = a.StaticMeshComponent
        c:SetMobility(2)
        c:SetStaticMesh(mesh)
        c:SetCollisionEnabled(0)
        a:SetActorScale3D({ X = 0.4, Y = 0.4, Z = 1.7 })
        local mi = c:CreateDynamicMaterialInstance(0, ue.find(SHAPE_MAT), FName("None"))
        if ue.valid(mi) then mi:SetVectorParameterValue(FName("Color"), { R = 0.8, G = 0.1, B = 0.1, A = 1 }) end
    end)
    return a
end

-- Attack previews come and go with every telegraphed strike: keep finished ones hidden and reuse them instead of
-- spawning an actor + poseable components (a frame hitch in VR) each time.
local GHOST_POOL_MAX = 6
local ghostPool = {}                -- [look] = { puppet, ... }
local function lookKey(info) return table.concat({ info.body or "", info.head or "", info.hair or "", info.mats or "" }, "|") end

local function takeGhost(info, at)
    local list = ghostPool[lookKey(info)]
    while list and #list > 0 do
        local p = table.remove(list)
        if ue.valid(p.actor) and ue.valid(p.pm) then
            p.id, p.info = info.id, info
            p.farTick, p.farAt, p.lastRoot = nil, nil, nil
            p.unhide = true                                    -- shown once its bones have the new pose
            pcall(function() p.actor:K2_SetActorLocation(at, false, {}, true) end)
            return p
        end
    end
    return nil
end

local function clearGhostPool()
    for _, list in pairs(ghostPool) do
        for _, p in ipairs(list) do if p.actor then ue.destroy(p.actor) end end
    end
    ghostPool = {}
end

local function createPuppet(info, at)
    if info.kind == 1 then
        local g = takeGhost(info, at)
        if g then return g end
    end
    local p = { id = info.id, info = info, bones = {}, nextCreate = 0 }
    local body = ue.find(info.body)
    local cls = ue.find(ACTOR_CLASS, false)
    if body and cls then
        local actor = ue.spawn(cls, at)
        if actor then
            local ok, err = pcall(function()
                p.pm = addPoseable(actor, body)
                -- the game's own material assets for each slot (colour tints applied by the host's blueprint are not shared)
                local i = 0
                for path in (info.mats .. ";"):gmatch("([^;]*);") do
                    if path ~= "" then
                        local m = ue.find(unpack_(path))
                        if m then pcall(function() p.pm:SetMaterial(i, m) end) end
                    end
                    i = i + 1
                end
                for _, extra in ipairs({ info.head, info.hair }) do
                    if extra ~= "" then
                        local em = ue.find(extra)
                        if em then
                            local c2 = addPoseable(actor, em)
                            pcall(function() c2:SetMasterPoseComponent(p.pm, true) end)   -- head/hair follow the body's bones
                            p.extra = p.extra or {}
                            p.extra[#p.extra + 1] = c2
                        end
                    end
                end
            end)
            if ok then
                p.actor = actor
                logRL("puppet" .. info.id, string.format("enemies: puppet #%d created (body %s)", info.id, info.body:match("([^/]+)$") or "?"), 2)
                return p
            end
            ue.destroy(actor)
            logRL("puppetfail", "enemies: poseable puppet failed (" .. tostring(err) .. "), using a marker", 30)
        end
    else
        logRL("puppetmesh" .. info.id, "enemies: body mesh " .. tostring(info.body) .. " not available, using a marker", 30)
    end
    if info.kind == 1 then return nil end                              -- no placeholder for previews
    local m = createMarker(info, at)
    if not m then return nil end
    p.actor, p.marker = m, true
    return p
end

local function destroyPuppet(p, final)
    if not p then return end
    if not final and p.info and p.info.kind == 1 and not p.marker and ue.valid(p.actor) and ue.valid(p.pm) then
        local k = lookKey(p.info)
        local list = ghostPool[k] or {}
        if #list < GHOST_POOL_MAX then
            pcall(function() p.actor:SetActorHiddenInGame(true) end)
            list[#list + 1] = p
            ghostPool[k] = list
            return
        end
    end
    if p.actor then ue.destroy(p.actor) end
end

local function qmul(w1, x1, y1, z1, w2, x2, y2, z2)
    return w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2, w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
           w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2, w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2
end

-- Place the actor and set every streamed bone (world space, parents first). `pose` = numbers from the EN line.
local function applyPose(p, pose, now, rootOnly)
    local a = p.actor
    if not ue.valid(a) then return false end
    local rr = ue.quat2rot(pose.q[1], pose.q[2], pose.q[3], pose.q[4])
    a:K2_SetActorLocationAndRotation({ X = pose.root[1], Y = pose.root[2], Z = pose.root[3] }, rr, false, {}, true)
    p.lastRoot = pose.root
    if p.marker then
        local b0 = pose.bones[0]
        if b0 then a:K2_SetActorLocationAndRotation({ X = b0[1], Y = b0[2], Z = b0[3] }, { Pitch = 0, Yaw = rr.Yaw, Roll = 0 }, false, {}, true) end
        return true
    end
    if rootOnly then return true end                                   -- far away: the whole puppet moved, skip the bone calls
    local pm = p.pm
    if not ue.valid(pm) then return false end
    -- One transform table per puppet, refilled per bone (UE4SS copies it into an FTransform on each call):
    -- no garbage per bone per frame.
    local xf = p.xf
    if not xf then
        xf = { Rotation = { X = 0, Y = 0, Z = 0, W = 1 }, Translation = { X = 0, Y = 0, Z = 0 }, Scale3D = { X = 1, Y = 1, Z = 1 } }
        p.xf = xf
    end
    local s = p.info.scale
    local rot, tr, sc = xf.Rotation, xf.Translation, xf.Scale3D
    sc.X, sc.Y, sc.Z = s, s, s
    for i = 0, #BONES - 1 do
        local b = pose.bones[i]
        if b then
            rot.X, rot.Y, rot.Z, rot.W = b[4], b[5], b[6], b[7]
            tr.X, tr.Y, tr.Z = b[1], b[2], b[3]
            pm:SetBoneTransformByName(bname(i), xf, 0)                  -- EBoneSpaces::WorldSpace
        end
    end
    if p.unhide then
        p.unhide = nil
        pcall(function() a:SetActorHiddenInGame(false) end)
    end
    return true
end

-- EN id posture root(3) quat(4) n { idx pos(3) quat(4) }*   (t[1] = "EN")
function M.onPose(t)
    local id = tonumber(t[2])
    if not id then return end
    local n = tonumber(t[11]) or 0
    local pose = {
        posture = tonumber(t[3]) or 0,
        root = { tonumber(t[4]) or 0, tonumber(t[5]) or 0, tonumber(t[6]) or 0 },
        q = { tonumber(t[7]) or 0, tonumber(t[8]) or 0, tonumber(t[9]) or 0, tonumber(t[10]) or 1 },
        bones = {},
    }
    local i = 12
    for _ = 1, n do
        local idx = tonumber(t[i])
        if not idx then break end
        pose.bones[idx] = { tonumber(t[i + 1]) or 0, tonumber(t[i + 2]) or 0, tonumber(t[i + 3]) or 0,
                            tonumber(t[i + 4]) or 0, tonumber(t[i + 5]) or 0, tonumber(t[i + 6]) or 0, tonumber(t[i + 7]) or 1 }
        i = i + 8
    end
    pose.time = tonumber(t[i]) or 0
    pose.fresh = true
    C.pose[id] = pose
end

function M.onAnnounce(t)
    local info = unpackInfo(t)
    if not info.id then return end
    local old = C.info[info.id]
    C.info[info.id] = info
    local p = C.puppets[info.id]
    if p then p.info = info end
    if not old then ue.log(string.format("enemies: host enemy #%d announced (%s)", info.id, info.class:match("([^/]+)$") or "?")) end
end

-- E ENEMYST id hp max posture
function M.onState(t)
    local id = tonumber(t[3])
    local info = id and C.info[id]
    if not info then return end
    info.hp, info.max, info.posture = tonumber(t[4]) or info.hp, tonumber(t[5]) or info.max, tonumber(t[6]) or info.posture
end

function M.onDestroy(t)
    local id = tonumber(t[3])
    if not id then return end
    C.info[id] = nil
    C.pose[id] = nil
    destroyPuppet(C.puppets[id])
    C.puppets[id] = nil
    C.nextCreate[id] = nil                                          -- ids cycle through 65535: don't keep per-id state
    for limb = 0, 5 do C.claimAt[id .. ":" .. limb] = nil end
    C.tips = {}
end

local function sweepLocal(now)
    local victims = {}
    if now >= C.nextSweep then
        C.nextSweep = now + LIST_SCAN
        for _, a in ipairs(listEnemies()) do victims[#victims + 1] = a end
    end
    if now >= C.nextDeep then
        C.nextDeep = now + deepInterval()
        for _, a in ipairs(deepScan()) do victims[#victims + 1] = a end
    end
    drainFresh(now, victims)
    local n = 0
    for _, a in ipairs(victims) do
        if ue.valid(a) then ue.destroy(a) n = n + 1 end
    end
    if n > 0 then logRL("sweep", string.format("enemies: removed %d local enemies (the host's are shared instead)", n), 3) end
end

local function clientTick(now, sameMap)
    if not sameMap then return end
    sweepLocal(now)
    -- Puppets: create the ones we know about (one per tick), drop the ones the host no longer lists.
    for id, info in pairs(C.info) do
        local p = C.puppets[id]
        if not p and now >= (C.nextCreate[id] or 0) then
            local pose = C.pose[id]
            if pose then                                                -- wait for the first position so it never appears at the origin
                C.nextCreate[id] = now + 2
                local ok, res = pcall(createPuppet, info, { X = pose.root[1], Y = pose.root[2], Z = pose.root[3] })
                if ok and res then C.puppets[id] = res
                elseif not ok then logErr("puppet", res) end
                break
            end
        end
    end
    local cam
    pcall(function() cam = ue.pc().PlayerCameraManager:GetCameraLocation() end)
    for id, p in pairs(C.puppets) do
        if not C.info[id] or not ue.valid(p.actor) then
            destroyPuppet(p)
            C.puppets[id] = nil
        else
            local pose = C.pose[id]
            if pose and pose.fresh then
                local far = false
                if cam and pose.root[1] then
                    local dx, dy = pose.root[1] - cam.X, pose.root[2] - cam.Y
                    far = dx * dx + dy * dy > FAR_SKIP * FAR_SKIP
                end
                if not far then
                    pose.fresh = false
                    local ok, err = pcall(applyPose, p, pose, now, false)
                    if not ok then logErr("pose", err) end
                elseif now - (p.farAt or 0) >= 1 / FAR_HZ then
                    -- Far puppets: move the actor at FAR_HZ, pose the bones only every FAR_BONES_EVERY moves.
                    pose.fresh = false
                    p.farAt = now
                    p.farTick = (p.farTick or 0) + 1
                    local ok, err = pcall(applyPose, p, pose, now, p.farTick % FAR_BONES_EVERY ~= 1)
                    if not ok then logErr("pose", err) end
                end
            end
        end
    end
end

-- ------------------------------------------------------------------ client strikes on puppets

local function dist2(a, b) local x, y, z = a.X - b.X, a.Y - b.Y, a.Z - b.Z return x * x + y * y + z * z end
local function speed(v) return math.sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z) end

local function closestOnSeg(p, a, b)
    local abx, aby, abz = b.X - a.X, b.Y - a.Y, b.Z - a.Z
    local t = ((p.X - a.X) * abx + (p.Y - a.Y) * aby + (p.Z - a.Z) * abz) / math.max(abx * abx + aby * aby + abz * abz, 1e-6)
    t = math.max(0, math.min(1, t))
    return { X = a.X + abx * t, Y = a.Y + aby * t, Z = a.Z + abz * t }
end

local function bonePos(pose, i)
    local b = pose.bones[i]
    return b and { X = b[1], Y = b[2], Z = b[3] } or nil
end

-- Which part of the puppet does the point touch? Returns zone (0..3) or nil.
local function touching(pose, pt, reach)
    local h = bonePos(pose, 4)
    if h and dist2(pt, h) <= (HEAD_R + reach) ^ 2 then return 0 end
    for _, s in ipairs(SEGMENTS) do
        local a, b = bonePos(pose, s[1]), bonePos(pose, s[2])
        if a and b then
            local c = closestOnSeg(pt, a, b)
            if dist2(pt, c) <= (s[3] + reach) ^ 2 then return s[4] end
        end
    end
end

local function weaponSegment(handProp, handPos)
    local okI, items = pcall(require, "items")
    if not okI then return nil end
    local w = items.heldWeapon(handProp)
    if not w then C.tips[handProp] = nil return nil end
    local origin, extent = {}, {}
    local ok = pcall(function() w:GetActorBounds(true, origin, extent, false) end)
    if not ok or not origin.X then
        local o = w:K2_GetActorLocation()
        origin, extent = o, { X = 15, Y = 15, Z = 15 }
    end
    local dx, dy, dz = origin.X - handPos.X, origin.Y - handPos.Y, origin.Z - handPos.Z
    local d = math.sqrt(dx * dx + dy * dy + dz * dz)
    local half = math.sqrt(extent.X ^ 2 + extent.Y ^ 2 + extent.Z ^ 2)
    local len = math.min(d + half, 120)
    if d < 1 then d = 1 end
    local tip = { X = handPos.X + dx / d * len, Y = handPos.Y + dy / d * len, Z = handPos.Z + dz / d * len }
    local now = os.clock()
    local prev = C.tips[handProp]
    local vel = { X = 0, Y = 0, Z = 0 }
    if prev and now > prev.t and now - prev.t < 0.08 then
        local dt = now - prev.t
        vel = { X = (tip.X - prev.p.X) / dt, Y = (tip.Y - prev.p.Y) / dt, Z = (tip.Z - prev.p.Z) / dt }
    end
    C.tips[handProp] = { p = tip, t = now }
    local mass = 1
    pcall(function() mass = math.max(0.3, math.min(4, w["total mass"] or 1)) end)
    return tip, vel, mass
end

local function claim(id, limb, zone, point, vel, mass)
    local key2 = id .. ":" .. limb
    local now = os.clock()
    if C.claimAt[key2] and now - C.claimAt[key2] < CLAIM_COOLDOWN then return end
    C.claimAt[key2] = now
    net.send(string.format("EC %d %d %d %.1f %.1f %.1f %.0f %.0f %.0f %d %.2f", id, limb, zone, point.X, point.Y, point.Z, vel.X, vel.Y, vel.Z, C.pose[id].time or 0, mass or 0))
end

-- Called every tick after combat.detect(me) while in a session on the session map. me = pose.read() table.
function M.detect(me)
    if net.isHost or not me or not next(C.puppets) then return end
    local hands = {
        { prop = "HandLeft", hand = me.lhand, prev = me.prevL, hvel = me.lvel, limb = 0 },
        { prop = "HandRight", hand = me.rhand, prev = me.prevR, hvel = me.rvel, limb = 1 },
    }
    for _, h in ipairs(hands) do h.tip, h.tvel, h.mass = weaponSegment(h.prop, h.hand) end
    for id, p in pairs(C.puppets) do
        local pose = C.pose[id]
        local info = C.info[id]
        if pose and info and info.kind ~= 1 and info.posture ~= 4 and not p.marker and p.lastRoot then
            local r = p.lastRoot
            local near = false
            for _, h in ipairs(hands) do
                local dx, dy = h.hand.X - r[1], h.hand.Y - r[2]
                if dx * dx + dy * dy < 260 * 260 then near = true end
            end
            if near then
                for _, h in ipairs(hands) do
                    if h.tip then
                        if speed(h.tvel) >= MIN_CLAIM_SPEED and speed(h.hvel) * 2.4 >= MIN_CLAIM_SPEED then
                            local s = speed(h.tvel)
                            local cap = math.min(s, speed(h.hvel) * 2.4, 2400)
                            local v = { X = h.tvel.X / s * cap, Y = h.tvel.Y / s * cap, Z = h.tvel.Z / s * cap }
                            for k = 0, 8 do                              -- sample the weapon's length: ~12 cm steps
                                local f = k / 8
                                local pt = { X = h.hand.X + (h.tip.X - h.hand.X) * f, Y = h.hand.Y + (h.tip.Y - h.hand.Y) * f, Z = h.hand.Z + (h.tip.Z - h.hand.Z) * f }
                                local z = touching(pose, pt, CLAIM_REACH)
                                if z then claim(id, 5, z, pt, v, h.mass) break end
                            end
                        end
                    elseif speed(h.hvel) >= MIN_CLAIM_SPEED then
                        local start = h.prev or h.hand
                        local steps = math.max(1, math.ceil(math.sqrt(dist2(start, h.hand)) / 10))
                        for i = 1, steps do
                            local f = i / steps
                            local pt = { X = start.X + (h.hand.X-start.X)*f, Y = start.Y + (h.hand.Y-start.Y)*f,
                                         Z = start.Z + (h.hand.Z-start.Z)*f }
                            local z = touching(pose, pt, CLAIM_REACH)
                            if z then claim(id, h.limb, z, pt, h.hvel, 0) break end
                        end
                    end
                end
            end
        end
    end
end

-- ================================================================== driver

local mode = nil          -- nil / "host" / "client"

local function clearHost()
    -- Tell the sidecar these are gone: an announce that raced the map change would otherwise leave an immortal puppet.
    if mode == "host" then for id in pairs(H.byId) do net.send("ED " .. id) end end
    H.byId, H.byKey, H.count, H.nextList, H.nextDeep, H.nextGhost = {}, {}, 0, 0, 0, 0
    for _, p in pairs(H.proxies) do ue.destroy(p) end
    H.proxies = {}
end

local function clearClient()
    for _, p in pairs(C.puppets) do destroyPuppet(p, true) end
    clearGhostPool()
    C.info, C.puppets, C.pose, C.nextCreate, C.claimAt, C.tips = {}, {}, {}, {}, {}, {}
    C.nextSweep, C.nextDeep = 0, 0
end

-- Drop everything we know (map change, left the session). Counts are restored by the next tick that isn't a client.
function M.reset()
    clearHost()
    clearClient()
    fresh = {}
end

-- inSession: joined or hosting; sameMap: we're on the session's map (items/avatars use the same flag).
function M.tick(inSes, sameMap)
    local now = os.clock()
    if not restoredCheck and ue.valid(ue.gi()) and now >= restoreRetryAt then
        restoreRetryAt = now + 2
        restoredCheck = M.restoreAfterCrash()
    end
    tryHook(now)
    local wantShared = inSes and (net.gameMode == 0 or net.aiFighters)
    local want = nil
    if wantShared then want = net.isHost and "host" or "client" end
    if want ~= mode then
        ue.log("enemies: " .. tostring(mode) .. " -> " .. tostring(want))
        if mode == "host" or want == "host" then clearHost() end
        if mode == "client" or want == "client" then clearClient() end
        fresh = {}
        mode = want
    end
    applyCounts(mode == "client")
    if not mode then return end
    if mode == "host" then
        if sameMap then
            local ok, err = pcall(hostTick, now)
            if not ok then logErr("host tick", err) end
        end
    else
        local ok, err = pcall(clientTick, now, sameMap)
        if not ok then logErr("client tick", err) end
    end
end

function M.count()
    local n = 0
    for _ in pairs(mode == "host" and H.byId or C.puppets) do n = n + 1 end
    return n
end

return M
