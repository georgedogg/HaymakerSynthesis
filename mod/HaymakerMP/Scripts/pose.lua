-- Reads the local VR player's tracked pose from the game, in WORLD space (cm).
-- Verified in dumps/CXXHeaderDump:
--   native VRPawnBase: VRCameraComponent, MotionControllerComponentLeft/Right (pointers, null in the CDO and
--     filled at runtime), HandLeft/HandRight (VRHandBase actors = the physics hands, GetSqueezeAmount).
--   BP_VRBasePawn_C (parent of BP_VRPhysicsPawn_V2C and BP_VRMenuPawn): its own components Camera,
--     MotionControllerLeft/Right (the only camera/controller subobjects in the live object dump).
--   APlayerController.PlayerCameraManager: GetCameraLocation/GetCameraRotation (the real rendered viewpoint).
-- Every location comes from K2_GetComponentLocation / K2_GetActorLocation, i.e. world space, never relative.
local ue = require("ue")
local M = {}
local fighters = require("fighters")

local HAND_GRIP = 1; local RIGHT_GRIP = 2; local BLOCKING = 32
local HAND_MAX_FROM_HEAD = 160   -- cm; a physics hand further away is stuck/lagging (teleport, respawn)
local ROOT_MAX_FROM_HEAD = 100   -- cm horizontal; root is moved under the head beyond this

local function prop(o, name)
    local ok, v = pcall(function() return o[name] end)
    if ok and ue.valid(v) then return v end
    return nil
end

local function finite(x) return type(x) == "number" and x == x and x ~= math.huge and x ~= -math.huge end
local function finiteV(v) return v ~= nil and finite(v.X) and finite(v.Y) and finite(v.Z) end
local function dist2(a, b) local dx, dy, dz = a.X - b.X, a.Y - b.Y, a.Z - b.Z return dx * dx + dy * dy + dz * dz end
local function copy(v) return { X = v.X, Y = v.Y, Z = v.Z } end

-- Where the local player's eyes really are: the pawn camera component that matches the player camera
-- manager's view (VRCameraComponent and the BP "Camera" may be the same object; if they are not, only the
-- one used for the view follows the HMD). Returns location, rotation or nil.
local function viewCamera(pawn)
    local cams = {}
    local c1, c2 = prop(pawn, "VRCameraComponent"), prop(pawn, "Camera")
    if c1 then cams[#cams + 1] = c1 end
    if c2 and c2 ~= c1 then cams[#cams + 1] = c2 end
    local pcmLoc
    pcall(function()
        local pcm = ue.pc().PlayerCameraManager
        if ue.valid(pcm) then
            local l = pcm:GetCameraLocation()
            pcmLoc = { X = l.X, Y = l.Y, Z = l.Z }
        end
    end)
    local best, bestD
    for _, c in ipairs(cams) do
        local ok, loc, rot = pcall(function()
            local l, r = c:K2_GetComponentLocation(), c:K2_GetComponentRotation()
            return { X = l.X, Y = l.Y, Z = l.Z }, { Pitch = r.Pitch, Yaw = r.Yaw, Roll = r.Roll }
        end)
        if ok and finiteV(loc) then
            local d = pcmLoc and finiteV(pcmLoc) and dist2(loc, pcmLoc) or 0
            if not best or d < bestD then best, bestD = { loc, rot }, d end
        end
    end
    if best then return best[1], best[2] end
    return nil
end

-- World-space head location/yaw of the local player (for menus, plates facing the viewer, etc.).
function M.viewer()
    local pawn = ue.pawn()
    if pawn then
        local loc, rot = viewCamera(pawn)
        if loc then return loc, rot.Yaw end
    end
    local ok, l, y = pcall(function()
        local pcm = ue.pc().PlayerCameraManager
        local a, r = pcm:GetCameraLocation(), pcm:GetCameraRotation()
        return { X = a.X, Y = a.Y, Z = a.Z }, r.Yaw
    end)
    if ok and finiteV(l) then return l, y end
    return nil
end

-- One hand: { loc, rot, vel, grip }, from the physics hand actor, else a motion controller component.
local lastPos = {}
-- Physics hands can report zero actor velocity while following the controller.
-- Only sweep adjacent samples from the same tracking source; reject tracking jumps.
local function tracked(side, source, now, h)
    local old = lastPos[side]
    lastPos[side] = { p = h.loc, t = now, source = source }
    local dt = old and now - old.t
    local native = finiteV(h.vel) and dist2(h.vel, { X=0,Y=0,Z=0 }) or 0
    if native == 0 or native > 2500^2 then native, h.vel = 0, ue.vec(0,0,0) end
    if old and source == old.source and dt >= 0.003 and dt <= 0.065 then
        local p, a = h.loc, old.p
        local travel = dist2(p, a)
        local measured = travel / (dt * dt)
        if measured <= 2400^2 and travel <= 60^2 then
            h.prev = a
            if measured > native then
                h.vel = ue.vec((p.X-a.X)/dt, (p.Y-a.Y)/dt, (p.Z-a.Z)/dt)
            end
        end
    end
    return h
end

local function readHand(pawn, side, head, now)
    local actor = prop(pawn, side == "L" and "HandLeft" or "HandRight")
    if actor then
        local ok, h = pcall(function()
            local l, r = actor:K2_GetActorLocation(), actor:K2_GetActorRotation()
            local v = actor:GetVelocity()
            local g = 0
            pcall(function() g = actor:GetSqueezeAmount() end)
            return { loc = copy(l), rot = { Pitch = r.Pitch, Yaw = r.Yaw, Roll = r.Roll }, vel = copy(v), grip = tonumber(g) or 0 }
        end)
        if ok and finiteV(h.loc) and dist2(h.loc, head) < HAND_MAX_FROM_HEAD ^ 2 then
            return tracked(side, "hand", now, h)
        end
    end
    for _, name in ipairs(side == "L" and { "MotionControllerComponentLeft", "MotionControllerLeft" }
                                      or { "MotionControllerComponentRight", "MotionControllerRight" }) do
        local mc = prop(pawn, name)
        if mc then
            local ok, l, r = pcall(function()
                local a, b = mc:K2_GetComponentLocation(), mc:K2_GetComponentRotation()
                return copy(a), { Pitch = b.Pitch, Yaw = b.Yaw, Roll = b.Roll }
            end)
            if ok and finiteV(l) and dist2(l, head) < HAND_MAX_FROM_HEAD ^ 2 then
                return tracked(side, name, now, { loc = l, rot = r, grip = 0 })
            end
        end
    end
    return nil
end

-- Hands hanging at the sides of the body, so the player is still drawn when no hand can be read.
local function restingHand(head, yaw, side)
    local r = math.rad(yaw)
    local rx, ry = -math.sin(r), math.cos(r)     -- right vector
    local s = side == "L" and -1 or 1
    return { loc = ue.vec(head.X + rx * 25 * s, head.Y + ry * 25 * s, head.Z - 75),
             rot = { Pitch = -90, Yaw = yaw, Roll = 0 }, vel = ue.vec(0, 0, 0), grip = 0 }
end

-- Returns (line for the sidecar "P ..." command, table with world-space values for local use) or nil.
function M.read()
    local pawn = ue.pawn()
    if not pawn then return nil end
    local head, hrot = viewCamera(pawn)
    if not head then return nil end
    local now = os.clock()

    local L = readHand(pawn, "L", head, now) or restingHand(head, hrot.Yaw, "L")
    local R = readHand(pawn, "R", head, now) or restingHand(head, hrot.Yaw, "R")

    -- Root = pawn actor location (the capsule). Head/hands go on the wire relative to it (int16 mm,
    -- +-32 m), and the host checks reach against it, so keep it under the head if the two drift apart.
    local root
    pcall(function() root = copy(pawn:K2_GetActorLocation()) end)
    if not finiteV(root) then root = ue.vec(head.X, head.Y, head.Z - 90) end
    local dx, dy = head.X - root.X, head.Y - root.Y
    if dx * dx + dy * dy > ROOT_MAX_FROM_HEAD ^ 2 then root.X, root.Y = head.X, head.Y end
    if math.abs(head.Z - root.Z) > 300 then root.Z = head.Z - 90 end

    local hx, hy, hz, hw = ue.rot2quat(hrot)
    local lqx, lqy, lqz, lqw = ue.rot2quat(L.rot)
    local rqx, rqy, rqz, rqw = ue.rot2quat(R.rot)
    local ll, rl, lv, rv = L.loc, R.loc, L.vel, R.vel

    local flags = (fighters.selected - 1) << 6
    if L.grip > 0.5 then flags = flags | HAND_GRIP end
    if R.grip > 0.5 then flags = flags | RIGHT_GRIP end
    -- Guard: both hands raised in front of the face.
    local function nearFace(p)
        return dist2(p, head) < 35 * 35 and p.Z > head.Z - 30
    end
    if nearFace(ll) and nearFace(rl) then flags = flags | BLOCKING end

    local vals = { root.X, root.Y, root.Z, hrot.Yaw,
        head.X, head.Y, head.Z, hx, hy, hz, hw,
        ll.X, ll.Y, ll.Z, lqx, lqy, lqz, lqw,
        rl.X, rl.Y, rl.Z, rqx, rqy, rqz, rqw,
        lv.X, lv.Y, lv.Z, rv.X, rv.Y, rv.Z }
    for i = 1, #vals do
        -- "nan"/"inf" would parse as 0 in the sidecar and put the avatar at the world origin.
        if not finite(vals[i]) then return nil end
    end

    local f = string.format
    local line = f("P %.1f %.1f %.1f %.1f %.1f %.1f %.1f %.4f %.4f %.4f %.4f %.1f %.1f %.1f %.4f %.4f %.4f %.4f %.1f %.1f %.1f %.4f %.4f %.4f %.4f %.0f %.0f %.0f %.0f %.0f %.0f %d",
        root.X, root.Y, root.Z, hrot.Yaw,
        head.X, head.Y, head.Z, hx, hy, hz, hw,
        ll.X, ll.Y, ll.Z, lqx, lqy, lqz, lqw,
        rl.X, rl.Y, rl.Z, rqx, rqy, rqz, rqw,
        lv.X, lv.Y, lv.Z, rv.X, rv.Y, rv.Z, flags)
    return line, {
        root = root, head = head, yaw = hrot.Yaw,
        lhand = ll, rhand = rl, prevL = L.prev, prevR = R.prev, lvel = lv, rvel = rv, flags = flags,
    }
end

-- Decode the sidecar's pose array (same field order) into a table. Returns nil if it is short/invalid.
function M.decode(p)
    if type(p) ~= "table" or #p < 25 then return nil end
    for i = 1, 25 do if not finite(p[i]) then return nil end end
    local function n(i) return finite(p[i]) and p[i] or 0 end
    return {
        root = { X = p[1], Y = p[2], Z = p[3] }, yaw = p[4],
        head = { X = p[5], Y = p[6], Z = p[7] }, headq = { p[8], p[9], p[10], p[11] },
        lhand = { X = p[12], Y = p[13], Z = p[14] }, lq = { p[15], p[16], p[17], p[18] },
        rhand = { X = p[19], Y = p[20], Z = p[21] }, rq = { p[22], p[23], p[24], p[25] },
        lvel = { X = n(26), Y = n(27), Z = n(28) }, rvel = { X = n(29), Y = n(30), Z = n(31) },
        flags = math.tointeger(n(32)) or 0,
    }
end

return M
