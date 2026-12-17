-- Remote player avatars. Primary: the game's own humanoid SkeletalMesh on an engine PoseableMeshComponent whose
-- head/arms/hands bones are driven from the network pose (see the "skeletal avatar" section). Fallback (kept):
-- primitive shapes, used when the mesh/component cannot be created or the bone drive fails validation.
-- Primitive-avatar facts:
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
local PARTS = { "skelActor", "head", "visor", "neck", "torso", "larm", "rarm", "lhand", "rhand", "tag", "barBg", "barFg" }
local REQUIRED = { "head", "torso", "lhand", "rhand", "larm", "rarm", "tag" }
local REQUIRED_SKEL = { "skelActor", "tag", "barBg", "barFg" }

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

-- ------------------------------------------------------------------ skeletal avatar (game's own mesh)
-- Verified in dumps (UE4SS_ObjectDump.txt): /Script/Engine.PoseableMeshComponent with SetBoneTransformByName
-- (BoneName, InTransform, BoneSpace), GetBoneTransformByName, ResetBoneTransformByName; EBoneSpaces
-- WorldSpace=0 ComponentSpace=1; SkinnedMeshComponent:SetSkeletalMesh(NewMesh, bReinitPose), GetBoneIndex;
-- Actor:AddComponentByClass(Class, bManualAttachment, RelativeTransform, bDeferredFinish).
-- The player body is a UE4-mannequin-skeleton mesh (bone props upperarm_r / hand_r on BP_VRPhysicsPawn_V2C and
-- BP_Enemy; ABP_EpicBody_VRAvatar). Candidate meshes (all SkeletalMesh objects in the dump): the local pawn's
-- own Mesh asset first, then the known player/enemy skins.
local ACTOR_CLASS = "/Script/Engine.Actor"
local POSEABLE_CLASS = "/Script/Engine.PoseableMeshComponent"
local MESH_CANDIDATES = {
    "/Game/PlayerSkinWithStatusPlane.PlayerSkinWithStatusPlane",
    "/Game/QuestMan2.QuestMan2",
    "/Game/BaseGuy.BaseGuy",
    "/Game/Man/Mesh/Full/MMAplayerSomeTorso.MMAplayerSomeTorso",
    "/Game/SKM_Enemy_Medium_MMA.SKM_Enemy_Medium_MMA",
}
local DRIVEN = { "head", "upperarm_l", "upperarm_r", "lowerarm_l", "lowerarm_r", "hand_l", "hand_r" }
local FINGER = { l = "middle_01_l", r = "middle_01_r" }   -- optional, gives the finger direction for hand aim
-- Tunables (cm / degrees) to adjust once seen in VR.
local EYE_FWD, EYE_UP = 7, 12            -- tracked eye point relative to the head bone, in head frame
local HAND_BACK_ROLL = { l = 90, r = -90 } -- roll about the finger axis: back of hand outward when the controller is "thumb up"
local ELBOW_OUT, ELBOW_DOWN = 0.45, 1.0  -- elbow pole hint weights
local VALIDATE_AFTER, VALIDATE_TOL, VALIDATE_GIVEUP = 20, 25, 90

local ZERO_ROT = { Pitch = 0, Yaw = 0, Roll = 0 }
local skelFailed, skelFailLogged = false, false
local skelCreateFails = 0
local meshObj, meshName          -- cached chosen mesh (a UObject) and its label

local function finite(x) return type(x) == "number" and x == x and x ~= math.huge and x ~= -math.huge end

-- quaternions as { x, y, z, w } (Hamilton, matches ue.rot2quat / qForward above)
local function qmul(a, b)
    return {
        a[4] * b[1] + a[1] * b[4] + a[2] * b[3] - a[3] * b[2],
        a[4] * b[2] - a[1] * b[3] + a[2] * b[4] + a[3] * b[1],
        a[4] * b[3] + a[1] * b[2] - a[2] * b[1] + a[3] * b[4],
        a[4] * b[4] - a[1] * b[1] - a[2] * b[2] - a[3] * b[3],
    }
end
local function qinv(q) return { -q[1], -q[2], -q[3], q[4] } end
local function qnorm(q)
    local l = math.sqrt(q[1] ^ 2 + q[2] ^ 2 + q[3] ^ 2 + q[4] ^ 2)
    if l < 1e-9 then return { 0, 0, 0, 1 } end
    return { q[1] / l, q[2] / l, q[3] / l, q[4] / l }
end
local function qyaw(deg) local h = math.rad(deg) / 2 return { 0, 0, math.sin(h), math.cos(h) } end
local function qaxis(ax, ay, az, deg)
    local h = math.rad(deg) / 2
    local s = math.sin(h)
    return { ax * s, ay * s, az * s, math.cos(h) }
end
local function qrot(q, v)   -- rotate vector {x,y,z}
    local qx, qy, qz, qw = q[1], q[2], q[3], q[4]
    local tx, ty, tz = 2 * (qy * v[3] - qz * v[2]), 2 * (qz * v[1] - qx * v[3]), 2 * (qx * v[2] - qy * v[1])
    return {
        v[1] + qw * tx + (qy * tz - qz * ty),
        v[2] + qw * ty + (qz * tx - qx * tz),
        v[3] + qw * tz + (qx * ty - qy * tx),
    }
end
local function vsub(a, b) return { a[1] - b[1], a[2] - b[2], a[3] - b[3] } end
local function vadd(a, b) return { a[1] + b[1], a[2] + b[2], a[3] + b[3] } end
local function vmul(a, k) return { a[1] * k, a[2] * k, a[3] * k } end
local function vdot(a, b) return a[1] * b[1] + a[2] * b[2] + a[3] * b[3] end
local function vcross(a, b) return { a[2] * b[3] - a[3] * b[2], a[3] * b[1] - a[1] * b[3], a[1] * b[2] - a[2] * b[1] } end
local function vlen(a) return math.sqrt(vdot(a, a)) end
local function vunit(a)
    local l = vlen(a)
    if l < 1e-6 then return { 0, 0, 1 } end
    return { a[1] / l, a[2] / l, a[3] / l }
end
-- shortest rotation taking unit vector a onto unit vector b
local function qfromto(a, b)
    local d = vdot(a, b)
    if d < -0.99999 then
        local ax = vcross(a, { 1, 0, 0 })
        if vlen(ax) < 1e-3 then ax = vcross(a, { 0, 1, 0 }) end
        ax = vunit(ax)
        return { ax[1], ax[2], ax[3], 0 }
    end
    local c = vcross(a, b)
    return qnorm({ c[1], c[2], c[3], 1 + d })
end
local function xform(loc, q)
    return { Rotation = { X = q[1], Y = q[2], Z = q[3], W = q[4] },
             Translation = { X = loc[1], Y = loc[2], Z = loc[3] }, Scale3D = { X = 1, Y = 1, Z = 1 } }
end
-- Bone setting runs ~6 times per avatar per frame: reuse one transform table (UE4SS copies it on each call) and
-- build each bone's FName once instead of per call.
local XF = { Rotation = { X = 0, Y = 0, Z = 0, W = 1 }, Translation = { X = 0, Y = 0, Z = 0 }, Scale3D = { X = 1, Y = 1, Z = 1 } }
local FN = setmetatable({}, { __index = function(t, k) local v = FName(k) t[k] = v return v end })
local function tv(v) return { v.X, v.Y, v.Z } end

local function logSkelFail(msg)
    skelFailed = true
    if not skelFailLogged then
        skelFailLogged = true
        ue.log("avatar: game-mesh avatar unavailable, using primitive avatars: " .. tostring(msg))
    end
end

local function hasBones(comp)
    for _, b in ipairs(DRIVEN) do
        local ok, idx = pcall(function() return comp:GetBoneIndex(FN[b]) end)
        if not ok or type(idx) ~= "number" or idx < 0 then return false, b end
    end
    return true
end

-- Local pawn's own body mesh asset (preferred: it is the official player model).
local function localPawnMesh()
    local ok, m = pcall(function()
        local pawn = ue.pawn()
        if not pawn then return nil end
        local c = pawn.Mesh
        if ue.valid(c) then
            local sm = c.SkeletalMesh
            if ue.valid(sm) then return sm end
        end
        return nil
    end)
    if ok and ue.valid(m) then return m end
    return nil
end

-- Try to put a mesh on the component and verify the driven bones exist. Returns true or false, why.
local function tryMesh(comp, mesh)
    local ok, err = pcall(function() comp:SetSkeletalMesh(mesh, true) end)
    if not ok then return false, tostring(err) end
    local has, missing = hasBones(comp)
    if not has then return false, "missing bone " .. tostring(missing) end
    return true
end

local function chooseMesh(comp)
    if ue.valid(meshObj) then
        local ok, why = tryMesh(comp, meshObj)
        if ok then return true end
        meshObj = nil
        ue.log("avatar: cached mesh failed: " .. tostring(why))
    end
    local tried = {}
    local lm = localPawnMesh()
    local cands = {}
    if lm then cands[#cands + 1] = { lm, "local pawn mesh" } end
    for _, path in ipairs(MESH_CANDIDATES) do
        local m = ue.find(path)
        if m then cands[#cands + 1] = { m, path } end
    end
    for _, c in ipairs(cands) do
        local ok, why = tryMesh(comp, c[1])
        if ok then
            meshObj, meshName = c[1], c[2]
            ue.log("avatar: using game mesh " .. c[2])
            return true
        end
        tried[#tried + 1] = c[2] .. " (" .. tostring(why) .. ")"
    end
    return false, "no usable mesh: " .. (#tried > 0 and table.concat(tried, "; ") or "none loaded")
end

local function makeHud(av, at)
    local err
    local hud = {
        { "barBg", CUBE, ue.vec(0.006, BAR_W / 100, 0.035), DARK },
        { "barFg", CUBE, ue.vec(0.008, BAR_W / 100, 0.03), { R = 0.1, G = 0.9, B = 0.2 } },
    }
    for _, s in ipairs(hud) do
        local a, mi = part(s[2], s[3], s[4], at)
        if not a then return s[1] .. ": " .. tostring(mi) end
        av[s[1]], av.mi[s[1]], av.base[s[1]] = a, mi, s[4]
    end
    local t, e = plate(at)
    if not t then return "tag: " .. tostring(e) end
    av.tag = t
    return nil
end

-- Returns avatar or nil, error (does not register/log; M.create does).
local function createSkel(id, name, at)
    local actCls, compCls = ue.find(ACTOR_CLASS), ue.find(POSEABLE_CLASS)
    if not actCls then return nil, "class " .. ACTOR_CLASS .. " not found" end
    if not compCls then return nil, "class " .. POSEABLE_CLASS .. " not found" end
    local actor = ue.spawn(actCls, at)
    if not actor then return nil, "SpawnActor(Actor) failed" end
    local av = { id = id, name = name, ragdoll = false, flashUntil = 0, mi = {}, base = {}, skelActor = actor,
                 skel = { frames = 0, ready = false } }
    local ok, err = pcall(function()
        local comp = actor:AddComponentByClass(compCls, false,
            xform({ at.X, at.Y, at.Z }, { 0, 0, 0, 1 }), false)
        if not ue.valid(comp) then error("AddComponentByClass returned no component") end
        av.skel.comp = comp
        pcall(function() comp:SetMobility(2) end)
        local mok, why = chooseMesh(comp)
        if not mok then error(why) end
        pcall(function() comp:SetCollisionEnabled(0) end)
        pcall(function() comp:SetGenerateOverlapEvents(false) end)
        pcall(function() comp:SetVisibility(false, false) end)   -- hidden until the reference pose is captured
    end)
    if not ok then
        ue.destroy(actor)
        return nil, tostring(err)
    end
    local herr = makeHud(av, at)
    if herr then
        destroyParts(av)
        return nil, herr
    end
    return av
end

-- Reads the ref pose (component space) of the driven bones. Returns true when plausible.
local function captureRef(av)
    local comp, sk = av.skel.comp, av.skel
    local ref = {}
    local names = {}
    for _, b in ipairs(DRIVEN) do names[#names + 1] = b end
    names[#names + 1] = FINGER.l
    names[#names + 1] = FINGER.r
    for _, b in ipairs(names) do
        local ok, t = pcall(function()
            local x = comp:GetBoneTransformByName(FN[b], 1)
            local r, l = x.Rotation, x.Translation
            return { q = { r.X, r.Y, r.Z, r.W }, p = { l.X, l.Y, l.Z } }
        end)
        if ok and t then
            local good = true
            for i = 1, 3 do if not finite(t.p[i]) then good = false end end
            for i = 1, 4 do if not finite(t.q[i]) then good = false end end
            if good then ref[b] = { q = qnorm(t.q), p = t.p } end
        end
    end
    for _, b in ipairs(DRIVEN) do if not ref[b] then return false end end
    -- not yet evaluated when the hand sits exactly on the upper arm or everything is at the origin
    if vlen(vsub(ref.hand_r.p, ref.upperarm_r.p)) < 5 or vlen(vsub(ref.upperarm_r.p, ref.upperarm_l.p)) < 5 then return false end
    if ref.head.p[3] < 20 then return false end
    sk.ref = ref
    -- mesh forward from the shoulder line (right = forward x ... : forward = right x up)
    local r = vunit({ ref.upperarm_r.p[1] - ref.upperarm_l.p[1], ref.upperarm_r.p[2] - ref.upperarm_l.p[2], 0 })
    local fwd = vcross(r, { 0, 0, 1 })
    sk.meshYaw = math.deg(math.atan(fwd[2], fwd[1]))
    local function seg(a, b)
        sk[a .. "_" .. b] = vlen(vsub(ref[b].p, ref[a].p))
    end
    seg("upperarm_l", "lowerarm_l") seg("lowerarm_l", "hand_l")
    seg("upperarm_r", "lowerarm_r") seg("lowerarm_r", "hand_r")
    ue.log(string.format("avatar mesh '%s': headZ %.0f arm %.0f+%.0f meshYaw %.0f",
        tostring(meshName), ref.head.p[3], sk.upperarm_r_lowerarm_r, sk.lowerarm_r_hand_r, sk.meshYaw))
    return true
end

local function setBone(comp, bone, loc, q)
    local r, t = XF.Rotation, XF.Translation
    r.X, r.Y, r.Z, r.W = q[1], q[2], q[3], q[4]
    t.X, t.Y, t.Z = loc[1], loc[2], loc[3]
    comp:SetBoneTransformByName(FN[bone], XF, 0)   -- 0 = EBoneSpaces::WorldSpace
end

-- Drive one arm. `side` "l"/"r"; hand/handq are the network pose. Returns the commanded hand location.
local function driveArm(av, side, handPos, handQ, cq, cpos, bodyYaw)
    local sk = av.skel
    local comp, ref = sk.comp, sk.ref
    local up, lo, ha = "upperarm_" .. side, "lowerarm_" .. side, "hand_" .. side
    local function wpos(r) return vadd(cpos, qrot(cq, r.p)) end
    local function wrot(r) return qmul(cq, r.q) end

    local sh = wpos(ref[up])
    local L1, L2 = sk[up .. "_" .. lo], sk[lo .. "_" .. ha]
    local target = tv(handPos)
    local to = vsub(target, sh)
    local d = vlen(to)
    local maxD = (L1 + L2) * 0.999
    local dir = vunit(to)
    if d > maxD then target = vadd(sh, vmul(dir, maxD)) d = maxD end
    if d < 3 then d = 3 end
    -- two-bone solve with an elbow pole pointing down and outward
    local a = (L1 * L1 - L2 * L2 + d * d) / (2 * d)
    local h = math.sqrt(math.max(L1 * L1 - a * a, 0))
    local rightV = qrot(qyaw(bodyYaw), { 0, 1, 0 })
    local out = side == "r" and rightV or vmul(rightV, -1)
    local hint = vadd(vmul({ 0, 0, -1 }, ELBOW_DOWN), vmul(out, ELBOW_OUT))
    local pole = vsub(hint, vmul(dir, vdot(hint, dir)))
    pole = vunit(pole)
    local elbow = vadd(vadd(sh, vmul(dir, a)), vmul(pole, h))

    local refUpDir = vunit(vsub(ref[lo].p, ref[up].p))
    local refLoDir = vunit(vsub(ref[ha].p, ref[lo].p))
    -- ref directions are in component space; bring to world with cq
    local sUp = qfromto(qrot(cq, refUpDir), vunit(vsub(elbow, sh)))
    local sLo = qfromto(qrot(cq, refLoDir), vunit(vsub(target, elbow)))
    local upQ = qnorm(qmul(sUp, wrot(ref[up])))
    local loQ = qnorm(qmul(sLo, wrot(ref[lo])))

    -- hand: aim the fingers along the controller's forward, then roll so the back of the hand faces outward
    local handRefQ = wrot(ref[ha])
    local fref = FINGER[side] and ref[FINGER[side]]
    local fdirW = qrot(cq, vunit(vsub(fref and fref.p or ref[ha].p, ref[ha].p)))
    if not fref or vlen(vsub(fref.p, ref[ha].p)) < 1 then fdirW = qrot(cq, refLoDir) end
    local cx, cy, cz, cw = handQ[1], handQ[2], handQ[3], handQ[4]
    local ctl = { cx, cy, cz, cw }
    local want = qrot(ctl, { 1, 0, 0 })
    local swing = qfromto(fdirW, want)
    local base = qmul(swing, handRefQ)
    local backNow = qrot(swing, qrot(cq, { 0, 0, 1 }))                  -- ref palm-down: back of hand = +Z
    local backWant = qrot(ctl, qrot(qaxis(1, 0, 0, HAND_BACK_ROLL[side]), { 0, 0, 1 }))
    local function perp(v) return vunit(vsub(v, vmul(want, vdot(v, want)))) end
    local bn, bw = perp(backNow), perp(backWant)
    local ang = math.deg(math.atan(vdot(vcross(bn, bw), want), vdot(bn, bw)))
    local handQ2 = qnorm(qmul(qaxis(want[1], want[2], want[3], ang), base))

    setBone(comp, up, sh, upQ)
    setBone(comp, lo, elbow, loQ)
    setBone(comp, ha, target, handQ2)
    return target
end

local function readBoneLoc(comp, bone)
    local ok, l = pcall(function() local v = comp:GetBoneLocationByName(FN[bone], 0) return { v.X, v.Y, v.Z } end)
    if ok and l and finite(l[1]) and finite(l[2]) and finite(l[3]) then return l end
    return nil
end

local function resetDriven(av)
    for _, b in ipairs(DRIVEN) do pcall(function() av.skel.comp:ResetBoneTransformByName(FN[b]) end) end
end

-- Returns false when the avatar must be rebuilt as a primitive one.
local function updateSkel(av, p, down)
    local sk = av.skel
    local comp = sk.comp
    if not ue.valid(comp) then return false end
    sk.frames = sk.frames + 1
    if not sk.ref then
        if sk.frames >= 3 and captureRef(av) then
            -- ok, continue this frame
        else
            if sk.frames > 120 then logSkelFail("reference pose never became available") return false end
            pcall(function() comp:K2_SetWorldLocationAndRotation(p.head, ZERO_ROT, false, {}, true) end)
            return true
        end
    end
    local ref = sk.ref
    local cyaw = p.yaw - sk.meshYaw
    local cq = qyaw(cyaw)
    local yq = qyaw(p.yaw)

    if down then
        if not sk.down then
            sk.down = true
            resetDriven(av)
            local fl = sk.floorZ or (p.head.Z - 160)
            av.downPos = sk.lastPos or { X = p.head.X, Y = p.head.Y, Z = fl }
        end
        -- lie on the back, head toward -forward, where the player went down
        local dp = av.downPos
        local fx, fy = math.cos(math.rad(p.yaw)), math.sin(math.rad(p.yaw))
        local rv = qrot(yq, { 0, 1, 0 })                     -- body right axis
        local tip = qaxis(rv[1], rv[2], rv[3], -90)                -- face up, head toward -forward
        local rot = ue.quat2rot(table.unpack(qnorm(qmul(tip, cq))))
        pcall(function()
            comp:K2_SetWorldLocationAndRotation(ue.vec(dp.X + fx * 90, dp.Y + fy * 90, dp.Z + 14), rot, false, {}, true)
        end)
        return true
    end
    if sk.down then
        sk.down = false
        av.downPos = nil
    end

    -- component origin: head bone sits under the tracked eye point when the head is upright
    local eyeOff = qrot(yq, { EYE_FWD, 0, EYE_UP })
    local headBoneLevel = { p.head.X - eyeOff[1], p.head.Y - eyeOff[2], p.head.Z - eyeOff[3] }
    local headRefW = qrot(cq, ref.head.p)
    local cpos = vsub(headBoneLevel, headRefW)
    sk.floorZ = cpos[3]
    sk.lastPos = { X = cpos[1], Y = cpos[2], Z = cpos[3] }
    av.torsoCenter = ue.vec(p.head.X, p.head.Y, p.head.Z - 18 - M.TORSO_H / 2)

    comp:K2_SetWorldLocationAndRotation(ue.vec(cpos[1], cpos[2], cpos[3]), { Pitch = 0, Yaw = cyaw, Roll = 0 }, false, {}, true)

    -- head
    local hq = p.headq
    local delta = qmul(hq, qinv(yq))
    local headQ = qnorm(qmul(delta, qmul(cq, ref.head.q)))
    local hb = vsub(tv(p.head), qrot(hq, { EYE_FWD, 0, EYE_UP }))
    setBone(comp, "head", hb, headQ)

    -- arms
    local lt = driveArm(av, "l", p.lhand, p.lq, cq, cpos, p.yaw)
    local rt = driveArm(av, "r", p.rhand, p.rq, cq, cpos, p.yaw)

    if not sk.ready then
        pcall(function() comp:SetVisibility(true, false) end)
        sk.ready = true
        sk.readyAt = sk.frames
    end

    -- Validate once the engine has evaluated the bones: do they sit where we commanded?
    if not sk.validated and sk.frames - sk.readyAt >= VALIDATE_AFTER then
        local got = readBoneLoc(comp, "hand_r")
        local gh = readBoneLoc(comp, "head")
        if got then
            local err = vlen(vsub(got, rt))
            local herr = gh and vlen(vsub(gh, hb)) or 0
            if err <= VALIDATE_TOL and herr <= VALIDATE_TOL then
                sk.validated = true
                ue.log(string.format("avatar #%d skeletal drive validated (hand err %.1f cm, head err %.1f cm)", av.id, err, herr))
            elseif sk.frames - sk.readyAt >= VALIDATE_GIVEUP then
                logSkelFail(string.format("bone drive off target (hand %.0f cm, head %.0f cm)", err, herr))
                return false
            end
        elseif sk.frames - sk.readyAt >= VALIDATE_GIVEUP then
            logSkelFail("cannot read bones back")
            return false
        end
    end
    return true
end


local retryAt = {}

-- Spawns every part at `at` (the remote head). Returns the avatar or nil (logged, retried after RETRY_S).
function M.create(id, name, at)
    at = at or ue.vec(0, 0, 0)
    if not skelFailed then
        local sav, serr = createSkel(id, name, at)
        if sav then
            sav.color = COLORS[(id % #COLORS) + 1]
            M.list[id] = sav
            logRL("ok" .. id, "avatar (game mesh) created for " .. tostring(name) .. " (#" .. id .. ") at " .. fmtv(at), 5)
            return sav
        end
        -- A spawn can fail while the world is changing: only give up on game-mesh avatars after repeated failures.
        skelCreateFails = skelCreateFails + 1
        if skelCreateFails >= 3 then logSkelFail(serr)
        else logRL("skelfail" .. id, "avatar: game-mesh avatar failed (" .. tostring(serr) .. "), primitive for now", 5) end
    end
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
    if av.skel then return end   -- skeletal avatar lies down in updateSkel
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
    if av.skel then return end
    for _, k in ipairs(BODY) do setColor(av.mi[k], flashing and WHITE or av.base[k]) end
end

local function intact(av)
    if av.skel then
        for _, k in ipairs(REQUIRED_SKEL) do if not ue.valid(av[k]) then return false, k end end
        if not ue.valid(av.skel.comp) then return false, "skelComp" end
        return true
    end
    for _, k in ipairs(REQUIRED) do if not ue.valid(av[k]) then return false, k end end
    return true
end

-- Local viewer position, read once per tick for all plates (main.lua calls M.newFrame before updating avatars;
-- os.clock() alone can change mid-tick and re-read it per avatar).
local viewerAt, viewerStale = nil, true
function M.newFrame() viewerStale = true end
local function viewer()
    if viewerStale then viewerStale = false viewerAt = pose.viewer() end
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
        if down and av.skel and av.downPos then
            anchor = ue.vec(av.downPos.X, av.downPos.Y, av.downPos.Z + 20)
        elseif down and ue.valid(av.torso) then
            pcall(function() local l = av.torso:K2_GetActorLocation() anchor = ue.vec(l.X, l.Y, l.Z) end)
        end
        updatePlate(av, rp, anchor, down)
        if av.skel then
            if not updateSkel(av, p, down) then
                -- bone drive unusable: rebuild this avatar with primitives (skelFailed is now set)
                M.destroy(rp.id)
            end
        elseif not down then
            updateBody(av, p)
        end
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
