-- Remote player avatars built from engine primitives.
-- Verified in dumps: /Engine/BasicShapes/{Sphere,Cylinder,Cube} StaticMeshes and their BasicShapeMaterial are
-- cooked into this game (UE4SS_ObjectDump.txt); AStaticMeshActor.StaticMeshComponent,
-- ATextRenderActor.TextRender; UTextRenderComponent:SetText(FString) (plain Lua string; FText crashed 0.2.0);
-- UPrimitiveComponent SetCollisionEnabled/SetCollisionResponseToAllChannels/SetCollisionResponseToChannel/
-- SetCastShadow/CreateDynamicMaterialInstance(int32, UMaterialInterface*, FName); USceneComponent SetMobility.
-- Shapes are 100 cm, pivot at centre, so scale = size_cm / 100.
--
-- Parts never collide while the player is up (a kinematic collider moved every frame would shove the local
-- physics pawn/hands and could be grabbed). Hits are detected by distance in combat.lua, not by collision.
-- When the owner is knocked out the body parts simulate physics and only block world-static geometry.
local ue = require("ue")
local pose = require("pose")
local M = { list = {} }

local SPHERE = "/Engine/BasicShapes/Sphere.Sphere"
local CYL = "/Engine/BasicShapes/Cylinder.Cylinder"
local CUBE = "/Engine/BasicShapes/Cube.Cube"
local SHAPE_MAT = "/Engine/BasicShapes/BasicShapeMaterial.BasicShapeMaterial"
local SMA_CLASS = "/Script/Engine.StaticMeshActor"
local TEXT_CLASS = "/Script/Engine.TextRenderActor"

local COLORS = {
    { R = 0.85, G = 0.20, B = 0.15 }, { R = 0.15, G = 0.45, B = 0.90 }, { R = 0.20, G = 0.75, B = 0.30 },
    { R = 0.90, G = 0.70, B = 0.10 }, { R = 0.65, G = 0.25, B = 0.85 }, { R = 0.10, G = 0.75, B = 0.75 },
    { R = 0.95, G = 0.45, B = 0.10 }, { R = 0.80, G = 0.80, B = 0.80 },
}
local DARK = { R = 0.04, G = 0.04, B = 0.05 }
-- Used by combat.lua for hit volumes (cm). Torso centre = head - 18 - TORSO_H/2.
M.HEAD_R, M.TORSO_R, M.TORSO_H, M.HAND_R = 12, 18, 55, 6
local BAR_W = 40              -- cm, health bar above the head
local RETRY_S = 3             -- seconds between creation attempts after a failure

local BODY = { "head", "neck", "torso", "larm", "rarm", "lhand", "rhand" }
local RAGDOLL = { "head", "torso", "larm", "rarm", "lhand", "rhand" }
local PARTS = { "head", "visor", "neck", "torso", "larm", "rarm", "lhand", "rhand", "tag", "barBg", "barFg" }
local REQUIRED = { "head", "torso", "lhand", "rhand", "larm", "rarm", "tag" }

-- ------------------------------------------------------------------ logging (rate-limited)
local lastLog = {}
local function logRL(key, msg, interval)
    local now = os.clock()
    if (lastLog[key] or -1e9) + (interval or 5) > now then return end
    lastLog[key] = now
    ue.log(msg)
end

local function fmtv(v) return string.format("(%.0f, %.0f, %.0f)", v.X, v.Y, v.Z) end
local function lighter(c, t) return { R = c.R + (1 - c.R) * t, G = c.G + (1 - c.G) * t, B = c.B + (1 - c.B) * t } end

-- ------------------------------------------------------------------ spawning
local function setColor(mi, c)
    if ue.valid(mi) then
        pcall(function() mi:SetVectorParameterValue(FName("Color"), { R = c.R, G = c.G, B = c.B, A = 1 }) end)
    end
end

-- Returns actor, dynamic material (may be nil) or nil, error.
local function part(meshPath, scale, color, at)
    local cls, mesh = ue.find(SMA_CLASS), ue.find(meshPath)
    if not cls then return nil, "class " .. SMA_CLASS .. " not found" end
    if not mesh then return nil, "mesh " .. meshPath .. " not found" end
    local a = ue.spawn(cls, at)
    if not a then return nil, "SpawnActor(StaticMeshActor) failed" end
    local mi
    local ok, err = pcall(function()
        local c = a.StaticMeshComponent
        c:SetMobility(2)                     -- Movable (a spawned StaticMeshActor starts Static)
        c:SetStaticMesh(mesh)
        c:SetCollisionEnabled(0)             -- NoCollision
        a:SetActorScale3D(scale)
    end)
    if not ok then ue.destroy(a) return nil, "setup: " .. tostring(err) end
    pcall(function() a.StaticMeshComponent:SetGenerateOverlapEvents(false) end)
    pcall(function() a.StaticMeshComponent:SetCastShadow(false) end)
    pcall(function() a:SetActorHiddenInGame(false) end)
    pcall(function()
        mi = a.StaticMeshComponent:CreateDynamicMaterialInstance(0, ue.find(SHAPE_MAT), FName("None"))
    end)
    if ue.valid(mi) then setColor(mi, color) else mi = nil end
    return a, mi
end

local function plate(at)
    local cls = ue.find(TEXT_CLASS)
    if not cls then return nil, "class " .. TEXT_CLASS .. " not found" end
    local a = ue.spawn(cls, at)
    if not a then return nil, "SpawnActor(TextRenderActor) failed" end
    local ok, err = pcall(function()
        local t = a.TextRender
        t:SetHorizontalAlignment(1)   -- EHTA_Center
        t:SetVerticalAlignment(2)     -- EVRTA_TextBottom: text grows upward from the actor
        t:SetWorldSize(9)
        t:SetTextRenderColor({ R = 255, G = 255, B = 255, A = 255 })
    end)
    if not ok then logRL("plate", "avatar name plate style: " .. tostring(err), 30) end
    pcall(function() a.TextRender:SetCastShadow(false) end)
    return a
end

local function destroyParts(av)
    for _, k in ipairs(PARTS) do ue.destroy(av[k]) av[k] = nil end
end

local retryAt = {}

-- Spawns every part at `at` (the remote head). Returns the avatar or nil (logged, retried after RETRY_S).
function M.create(id, name, at)
    at = at or ue.vec(0, 0, 0)
    local color = COLORS[(id % #COLORS) + 1]
    local hand = lighter(color, 0.45)
    local av = { id = id, name = name, color = color, ragdoll = false, flashUntil = 0, mi = {}, base = {} }
    local specs = {
        { "head",  SPHERE, ue.vec(M.HEAD_R / 50, M.HEAD_R / 50, M.HEAD_R / 50 * 1.1), color },
        { "visor", CUBE,   ue.vec(0.04, 0.17, 0.05), DARK },
        { "neck",  CYL,    ue.vec(0.09, 0.09, 0.09), lighter(color, 0.25) },
        { "torso", CYL,    ue.vec(0.24, 0.38, M.TORSO_H / 100), color },   -- X = depth, Y = shoulder width
        { "larm",  CYL,    ue.vec(0.08, 0.08, 0.3), color },
        { "rarm",  CYL,    ue.vec(0.08, 0.08, 0.3), color },
        { "lhand", CUBE,   ue.vec(0.11, 0.09, 0.07), hand },
        { "rhand", CUBE,   ue.vec(0.11, 0.09, 0.07), hand },
        { "barBg", CUBE,   ue.vec(0.006, BAR_W / 100, 0.035), DARK },
        { "barFg", CUBE,   ue.vec(0.008, BAR_W / 100, 0.03), { R = 0.1, G = 0.9, B = 0.2 } },
    }
    local err
    for _, s in ipairs(specs) do
        local a, mi = part(s[2], s[3], s[4], at)
        if not a then err = s[1] .. ": " .. tostring(mi) break end
        av[s[1]], av.mi[s[1]], av.base[s[1]] = a, mi, s[4]
    end
    if not err then
        local t, e = plate(at)
        if t then av.tag = t else err = "tag: " .. tostring(e) end
    end
    if err then
        destroyParts(av)
        retryAt[id] = os.clock() + RETRY_S
        logRL("fail" .. id, "avatar create FAILED for " .. tostring(name) .. " (#" .. id .. "): " .. err .. " (retrying)", 10)
        return nil
    end
    M.list[id] = av
    logRL("ok" .. id, "avatar created for " .. tostring(name) .. " (#" .. id .. ") at " .. fmtv(at), 5)
    return av
end

function M.destroy(id)
    local av = M.list[id]
    if not av then return end
    destroyParts(av)
    M.list[id] = nil
end

function M.destroyAll() for id in pairs(M.list) do M.destroy(id) end end

-- ------------------------------------------------------------------ transforms
local ZERO_ROT = { Pitch = 0, Yaw = 0, Roll = 0 }

local function setXf(a, loc, rot)
    if ue.valid(a) then a:K2_SetActorLocationAndRotation(loc, rot or ZERO_ROT, false, {}, true) end
end

-- Rotator whose local Z axis points along unit vector (dx, dy, dz) (same result as MakeRotFromZ, roll 0).
local function rotFromZ(dx, dy, dz)
    local h = math.sqrt(dx * dx + dy * dy)
    return { Pitch = math.deg(math.atan(-h, dz)), Yaw = h > 1e-4 and math.deg(math.atan(dy, dx)) or 0, Roll = 0 }
end

-- Place a cylinder (100 cm tall along local Z at scale 1) between two points.
local function segment(a, p0, p1, radiusScale)
    if not ue.valid(a) then return end
    local dx, dy, dz = p1.X - p0.X, p1.Y - p0.Y, p1.Z - p0.Z
    local len = math.sqrt(dx * dx + dy * dy + dz * dz)
    if len < 1 then dx, dy, dz, len = 0, 0, 1, 1 end
    a:SetActorScale3D(ue.vec(radiusScale, radiusScale, len / 100))
    setXf(a, ue.vec((p0.X + p1.X) / 2, (p0.Y + p1.Y) / 2, (p0.Z + p1.Z) / 2), rotFromZ(dx / len, dy / len, dz / len))
end

-- Forward (X) axis of a quaternion.
local function qForward(q)
    local x, y, z, w = q[1], q[2], q[3], q[4]
    return 1 - 2 * (y * y + z * z), 2 * (x * y + w * z), 2 * (x * z - w * y)
end

local function setRagdoll(av, on)
    if av.ragdoll == on then return end
    av.ragdoll = on
    for _, k in ipairs(RAGDOLL) do
        local a = av[k]
        if ue.valid(a) then
            pcall(function()
                local c = a.StaticMeshComponent
                if on then
                    c:SetCollisionEnabled(3)                    -- QueryAndPhysics, needed to simulate
                    c:SetCollisionResponseToAllChannels(0)      -- ignore everything (players, hands, items)...
                    c:SetCollisionResponseToChannel(0, 2)       -- ...except ECC_WorldStatic: land on the floor
                    c:SetSimulatePhysics(true)
                else
                    c:SetSimulatePhysics(false)
                    c:SetCollisionEnabled(0)
                end
            end)
        end
    end
    for _, k in ipairs({ "visor", "neck" }) do
        if ue.valid(av[k]) then pcall(function() av[k]:SetActorHiddenInGame(on) end) end
    end
end

function M.flash(id)
    local av = M.list[id]
    if av then av.flashUntil = os.clock() + 0.15 end
end

local WHITE = { R = 1, G = 1, B = 1 }
local function tint(av, flashing)
    for _, k in ipairs(BODY) do setColor(av.mi[k], flashing and WHITE or av.base[k]) end
end

local function intact(av)
    for _, k in ipairs(REQUIRED) do if not ue.valid(av[k]) then return false, k end end
    return true
end

-- Local viewer position, refreshed once per tick for all plates.
local viewerAt, viewerT = nil, -1
local function viewer()
    local now = os.clock()
    if now ~= viewerT then viewerT = now viewerAt = pose.viewer() end
    return viewerAt
end

-- ------------------------------------------------------------------ per-frame update
local function plateText(rp, down)
    local s = tostring(rp.name or "?")
    local sc = rp.score
    if sc and sc.kills and sc.deaths then s = s .. string.format("   %d/%d", math.floor(sc.kills), math.floor(sc.deaths)) end
    if rp.posture == 1 then s = s .. "  (stunned)" elseif down then s = s .. "  (KO)" end
    return s
end

local function updatePlate(av, rp, anchor, down)
    local yaw = 0
    local h = viewer()
    if h then yaw = math.deg(math.atan(h.Y - anchor.Y, h.X - anchor.X)) end   -- +X (text front) faces the viewer
    local faceRot = { Pitch = 0, Yaw = yaw, Roll = 0 }
    if ue.valid(av.tag) then
        local ok, err = pcall(function()
            local txt = plateText(rp, down)
            if txt ~= av.tagText then av.tag.TextRender:SetText(txt) av.tagText = txt end
            setXf(av.tag, ue.vec(anchor.X, anchor.Y, anchor.Z + 32), faceRot)
        end)
        if not ok then logRL("tag" .. av.id, "avatar name plate: " .. tostring(err), 10) end
    end
    if ue.valid(av.barBg) and ue.valid(av.barFg) then
        local hp = math.max(0, math.min(1, (rp.health or 0) / (M.maxHealth or 100)))
        local ok, err = pcall(function()
            local r = math.rad(yaw)
            local fx, fy = math.cos(r), math.sin(r)          -- toward the viewer
            local rx, ry = -fy, fx                           -- bar's long axis
            local z = anchor.Z + 26
            setXf(av.barBg, ue.vec(anchor.X, anchor.Y, z), faceRot)
            if hp ~= av.lastHp then
                av.lastHp = hp
                av.barFg:SetActorScale3D(ue.vec(0.008, math.max(hp, 0.001) * BAR_W / 100, 0.03))
                setColor(av.mi.barFg, { R = 1 - hp, G = 0.15 + 0.75 * hp, B = 0.1 })
            end
            local shift = -(1 - hp) * BAR_W / 2              -- keep the bar left-aligned as it shrinks
            setXf(av.barFg, ue.vec(anchor.X + rx * shift + fx * 0.6, anchor.Y + ry * shift + fy * 0.6, z), faceRot)
        end)
        if not ok then logRL("bar" .. av.id, "avatar health bar: " .. tostring(err), 10) end
    end
end

local function updateBody(av, p)
    local head, q = p.head, p.headq
    local headRot = ue.quat2rot(q[1], q[2], q[3], q[4])
    local fx, fy, fz = qForward(q)
    -- The pose head is the eye point; the skull centre sits a little behind it.
    setXf(av.head, ue.vec(head.X - fx * 5, head.Y - fy * 5, head.Z - fz * 5), headRot)
    setXf(av.visor, ue.vec(head.X + fx * 6, head.Y + fy * 6, head.Z + fz * 6 + 1), headRot)

    local yawRot = { Pitch = 0, Yaw = p.yaw, Roll = 0 }
    local tc = ue.vec(head.X, head.Y, head.Z - 18 - M.TORSO_H / 2)   -- same volume combat.lua tests against
    av.torsoCenter = tc
    setXf(av.torso, tc, yawRot)
    setXf(av.neck, ue.vec(head.X, head.Y, head.Z - 15), yawRot)

    local lq, rq = p.lq, p.rq
    setXf(av.lhand, p.lhand, ue.quat2rot(lq[1], lq[2], lq[3], lq[4]))
    setXf(av.rhand, p.rhand, ue.quat2rot(rq[1], rq[2], rq[3], rq[4]))
    local yr = math.rad(p.yaw)
    local rx, ry = -math.sin(yr), math.cos(yr)   -- right vector from yaw
    local sh = head.Z - 24
    segment(av.larm, ue.vec(head.X - rx * 19, head.Y - ry * 19, sh), p.lhand, 0.08)
    segment(av.rarm, ue.vec(head.X + rx * 19, head.Y + ry * 19, sh), p.rhand, 0.08)
end

-- rp: net.remotes entry. Posture: 0 standing 1 stunned 2 ragdoll 3 down 4 dead.
-- Never throws (main.lua destroys the avatar on an error, which would rebuild it every frame).
function M.update(rp)
    local p = pose.decode(rp.pose)
    if not p then logRL("pose" .. tostring(rp.id), "avatar: bad pose for #" .. tostring(rp.id), 10) return end

    local av = M.list[rp.id]
    if av and not av.ragdoll then
        local ok, missing = intact(av)
        if not ok then
            logRL("lost" .. rp.id, "avatar #" .. rp.id .. " lost part '" .. missing .. "', rebuilding", 10)
            M.destroy(rp.id)
            av = nil
        end
    end
    if not av then
        if (retryAt[rp.id] or 0) > os.clock() then return end
        av = M.create(rp.id, rp.name, p.head)
        if not av then return end
    end
    av.name = rp.name

    local ok, err = pcall(function()
        local down = rp.posture == 2 or rp.posture == 3 or rp.posture == 4
        setRagdoll(av, down)

        local flashing = os.clock() < av.flashUntil
        if flashing ~= av.wasFlashing then
            av.wasFlashing = flashing
            tint(av, flashing)
        end

        -- Name plate + health bar float over the head (over the body while knocked out), facing us.
        local anchor = p.head
        if down and ue.valid(av.torso) then
            pcall(function() local l = av.torso:K2_GetActorLocation() anchor = ue.vec(l.X, l.Y, l.Z) end)
        end
        updatePlate(av, rp, anchor, down)
        if not down then updateBody(av, p) end
    end)
    if not ok then logRL("upd" .. rp.id, "avatar update #" .. rp.id .. ": " .. tostring(err), 10) end
end

-- Remove avatars of players no longer present.
function M.sync(remotes)
    for id in pairs(M.list) do
        if not remotes[id] then M.destroy(id) end
    end
end

return M
