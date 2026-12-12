-- Remote player avatars built from engine primitives (always present in any UE4 build):
-- head sphere, torso capsule, two arm segments, two hands and a name/health plate.
-- Parts are kinematic colliders that follow the interpolated network pose; when the owner is
-- knocked out they switch to simulated physics (ragdoll) until respawn.
local ue = require("ue")
local pose = require("pose")
local M = { list = {} }

local SPHERE = "/Engine/BasicShapes/Sphere.Sphere"
local CYL = "/Engine/BasicShapes/Cylinder.Cylinder"
local CUBE = "/Engine/BasicShapes/Cube.Cube"
local COLORS = {
    { R = 0.85, G = 0.20, B = 0.15 }, { R = 0.15, G = 0.45, B = 0.90 }, { R = 0.20, G = 0.75, B = 0.30 },
    { R = 0.90, G = 0.70, B = 0.10 }, { R = 0.65, G = 0.25, B = 0.85 }, { R = 0.10, G = 0.75, B = 0.75 },
    { R = 0.95, G = 0.45, B = 0.10 }, { R = 0.80, G = 0.80, B = 0.80 },
}
M.HEAD_R, M.TORSO_R, M.TORSO_H, M.HAND_R = 12, 18, 55, 6
local BAR_W = 40   -- cm, health bar above the head

local function part(meshPath, scale, color, collide)
    local a = ue.spawn(ue.find("/Script/Engine.StaticMeshActor"), ue.vec(0, 0, -100000))
    if not a then return nil end
    local ok, err = pcall(function()
        local c = a.StaticMeshComponent
        c:SetMobility(2)
        c:SetStaticMesh(ue.find(meshPath))
        a:SetActorScale3D(scale)
        c:SetCollisionProfileName(FName(collide and "BlockAllDynamic" or "NoCollision"), true)
        c:SetGenerateOverlapEvents(false)
        local mi = c:CreateDynamicMaterialInstance(0, nil, FName("None"))
        if ue.valid(mi) then
            mi:SetVectorParameterValue(FName("Color"), { R = color.R, G = color.G, B = color.B, A = 1 })
        end
        a.__mi = mi
    end)
    if not ok then ue.log("avatar part setup failed: " .. tostring(err)) end
    return a
end

local function plate()
    local a = ue.spawn(ue.find("/Script/Engine.TextRenderActor"), ue.vec(0, 0, -100000))
    if a then
        pcall(function()
            local t = a.TextRender
            t:SetHorizontalAlignment(1)  -- EHTA_Center
            t:SetWorldSize(10)
            t:SetTextRenderColor({ R = 255, G = 255, B = 255, A = 255 })
        end)
    end
    return a
end

function M.create(id, name)
    local color = COLORS[(id % #COLORS) + 1]
    local av = {
        id = id, name = name, color = color, ragdoll = false, flashUntil = 0,
        head = part(SPHERE, ue.vec(M.HEAD_R / 50, M.HEAD_R / 50, M.HEAD_R / 50), color, true),
        torso = part(CYL, ue.vec(M.TORSO_R / 50, M.TORSO_R / 50 * 0.75, M.TORSO_H / 100), color, true),
        larm = part(CYL, ue.vec(0.09, 0.09, 0.3), color, false),
        rarm = part(CYL, ue.vec(0.09, 0.09, 0.3), color, false),
        lhand = part(CUBE, ue.vec(0.1, 0.08, 0.06), color, true),
        rhand = part(CUBE, ue.vec(0.1, 0.08, 0.06), color, true),
        tag = plate(),
        barBg = part(CUBE, ue.vec(0.006, BAR_W / 100, 0.035), { R = 0.05, G = 0.05, B = 0.05 }, false),
        barFg = part(CUBE, ue.vec(0.008, BAR_W / 100, 0.03), { R = 0.1, G = 0.9, B = 0.2 }, false),
    }
    M.list[id] = av
    ue.log("avatar created for " .. name .. " (#" .. id .. ")")
    return av
end

local PARTS = { "head", "torso", "larm", "rarm", "lhand", "rhand", "tag", "barBg", "barFg" }

function M.destroy(id)
    local av = M.list[id]
    if not av then return end
    for _, k in ipairs(PARTS) do ue.destroy(av[k]) end
    M.list[id] = nil
end

function M.destroyAll() for id in pairs(M.list) do M.destroy(id) end end

local function setXf(a, loc, rot)
    if ue.valid(a) then a:K2_SetActorLocationAndRotation(loc, rot or { Pitch = 0, Yaw = 0, Roll = 0 }, false, {}, false) end
end

-- Place a cylinder (100 cm tall along local Z at scale 1) between two points.
local function segment(a, p0, p1, radiusScale)
    if not ue.valid(a) then return end
    local dx, dy, dz = p1.X - p0.X, p1.Y - p0.Y, p1.Z - p0.Z
    local len = math.sqrt(dx * dx + dy * dy + dz * dz)
    if len < 1 then len = 1 end
    local mid = ue.vec((p0.X + p1.X) / 2, (p0.Y + p1.Y) / 2, (p0.Z + p1.Z) / 2)
    local km = ue.math()
    local rot = km:MakeRotFromZ(ue.vec(dx / len, dy / len, dz / len))
    a:SetActorScale3D(ue.vec(radiusScale, radiusScale, len / 100))
    setXf(a, mid, rot)
end

local function setRagdoll(av, on)
    if av.ragdoll == on then return end
    av.ragdoll = on
    for _, k in ipairs({ "head", "torso", "lhand", "rhand", "larm", "rarm" }) do
        local a = av[k]
        if ue.valid(a) then
            pcall(function()
                local c = a.StaticMeshComponent
                if on then c:SetCollisionProfileName(FName("PhysicsActor"), true) end
                c:SetSimulatePhysics(on)
                if not on then
                    c:SetCollisionProfileName(FName((k == "larm" or k == "rarm") and "NoCollision" or "BlockAllDynamic"), true)
                end
            end)
        end
    end
end

function M.flash(id)
    local av = M.list[id]
    if av then av.flashUntil = os.clock() + 0.15 end
end

local function tint(av, c)
    for _, k in ipairs({ "head", "torso", "lhand", "rhand", "larm", "rarm" }) do
        local a = av[k]
        if a and a.__mi and ue.valid(a.__mi) then
            pcall(function() a.__mi:SetVectorParameterValue(FName("Color"), { R = c.R, G = c.G, B = c.B, A = 1 }) end)
        end
    end
end

-- rp: net.remotes entry. Posture: 0 standing 1 stunned 2 ragdoll 3 down 4 dead.
function M.update(rp)
    local av = M.list[rp.id] or M.create(rp.id, rp.name)
    local p = pose.decode(rp.pose)
    local down = rp.posture == 2 or rp.posture == 3 or rp.posture == 4
    setRagdoll(av, down)

    local flashing = os.clock() < av.flashUntil
    if flashing ~= av.wasFlashing then
        av.wasFlashing = flashing
        tint(av, flashing and { R = 1, G = 1, B = 1 } or av.color)
    end

    -- Name plate + health bar float over the head (over the body while knocked out), facing us.
    local yaw = 0
    local anchor = p.head
    if down and ue.valid(av.torso) then pcall(function() anchor = av.torso:K2_GetActorLocation() end) end
    pcall(function()
        local h = ue.pawn().VRCameraComponent:K2_GetComponentLocation()
        yaw = math.deg(math.atan(h.Y - anchor.Y, h.X - anchor.X))
    end)
    local hp = math.max(0, math.min(1, (rp.health or 0) / (M.maxHealth or 100)))
    if ue.valid(av.tag) then
        pcall(function()
            local sc = rp.score
            local txt = string.format("%s%s%s", rp.name, sc and string.format("   %d/%d", sc.kills, sc.deaths) or "",
                rp.posture == 1 and "  (stunned)" or (down and "  (KO)" or ""))
            if txt ~= av.tagText then av.tagText = txt av.tag.TextRender:SetText(txt) end
            setXf(av.tag, ue.vec(anchor.X, anchor.Y, anchor.Z + 34), { Pitch = 0, Yaw = yaw, Roll = 0 })
        end)
    end
    if ue.valid(av.barBg) and ue.valid(av.barFg) then
        pcall(function()
            local r = math.rad(yaw)
            local fx, fy = math.cos(r), math.sin(r)          -- toward the viewer
            local rx, ry = -fy, fx                           -- bar's long axis
            local z = anchor.Z + 26
            setXf(av.barBg, ue.vec(anchor.X, anchor.Y, z), { Pitch = 0, Yaw = yaw, Roll = 0 })
            if hp ~= av.lastHp then
                av.lastHp = hp
                av.barFg:SetActorScale3D(ue.vec(0.008, math.max(hp, 0.001) * BAR_W / 100, 0.03))
                local c = { R = 1 - hp, G = 0.15 + 0.75 * hp, B = 0.1 }
                if av.barFg.__mi and ue.valid(av.barFg.__mi) then av.barFg.__mi:SetVectorParameterValue(FName("Color"), { R = c.R, G = c.G, B = c.B, A = 1 }) end
            end
            local shift = -(1 - hp) * BAR_W / 2              -- keep the bar left-aligned as it shrinks
            setXf(av.barFg, ue.vec(anchor.X + rx * shift + fx * 0.6, anchor.Y + ry * shift + fy * 0.6, z), { Pitch = 0, Yaw = yaw, Roll = 0 })
        end)
    end
    if down then return end

    local yawRot = { Pitch = 0, Yaw = p.yaw, Roll = 0 }
    setXf(av.head, p.head, ue.quat2rot(p.headq[1], p.headq[2], p.headq[3], p.headq[4]))
    -- Torso hangs below the head, leaning with the neck; centre ~45 cm under the eyes.
    local tc = ue.vec(p.head.X, p.head.Y, p.head.Z - 18 - M.TORSO_H / 2)
    av.torsoCenter = tc
    setXf(av.torso, tc, yawRot)
    setXf(av.lhand, p.lhand, ue.quat2rot(p.lq[1], p.lq[2], p.lq[3], p.lq[4]))
    setXf(av.rhand, p.rhand, ue.quat2rot(p.rq[1], p.rq[2], p.rq[3], p.rq[4]))
    local yr = math.rad(p.yaw)
    local rx, ry = -math.sin(yr), math.cos(yr)   -- right vector from yaw
    local sh = p.head.Z - 25
    segment(av.larm, ue.vec(p.head.X - rx * 20, p.head.Y - ry * 20, sh), p.lhand, 0.09)
    segment(av.rarm, ue.vec(p.head.X + rx * 20, p.head.Y + ry * 20, sh), p.rhand, 0.09)
end

-- Remove avatars of players no longer present.
function M.sync(remotes)
    for id in pairs(M.list) do
        if not remotes[id] then M.destroy(id) end
    end
end

return M
