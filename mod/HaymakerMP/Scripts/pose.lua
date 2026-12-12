-- Reads the local VR player's tracked pose from the game (verified properties on VRPawnBase:
-- VRCameraComponent, HandLeft, HandRight; VRHandBase: GetSqueezeAmount).
local ue = require("ue")
local M = {}

local HAND_GRIP = 1; local RIGHT_GRIP = 2; local BLOCKING = 32

local function hand(h)
    local loc = h:K2_GetActorLocation()
    local qx, qy, qz, qw = ue.rot2quat(h:K2_GetActorRotation())
    local v = h:GetVelocity()
    local grip = 0
    pcall(function() grip = h:GetSqueezeAmount() end)
    return loc, qx, qy, qz, qw, v, grip
end

-- Returns (line for the sidecar "P ..." command, table with world-space values for local use) or nil.
function M.read()
    local pawn = ue.pawn()
    if not pawn then return nil end
    local hl, hr, cam = pawn.HandLeft, pawn.HandRight, pawn.VRCameraComponent
    if not ue.valid(cam) then return nil end
    if not (ue.valid(hl) and ue.valid(hr)) then
        -- Menu pawn (BP_VRMenuPawn) has no physics hands: use the motion controllers if present,
        -- otherwise hang the hands at the sides so the player is still visible to others.
        local mcl, mcr = pawn.MotionControllerComponentLeft, pawn.MotionControllerComponentRight
        if ue.valid(mcl) and ue.valid(mcr) then
            hl = { K2_GetActorLocation = function() return mcl:K2_GetComponentLocation() end,
                   K2_GetActorRotation = function() return mcl:K2_GetComponentRotation() end,
                   GetVelocity = function() return ue.vec(0, 0, 0) end }
            hr = { K2_GetActorLocation = function() return mcr:K2_GetComponentLocation() end,
                   K2_GetActorRotation = function() return mcr:K2_GetComponentRotation() end,
                   GetVelocity = function() return ue.vec(0, 0, 0) end }
        else
            return nil
        end
    end

    local root = pawn:K2_GetActorLocation()
    local head = cam:K2_GetComponentLocation()
    local hrot = cam:K2_GetComponentRotation()
    local hx, hy, hz, hw = ue.rot2quat(hrot)
    local ll, lqx, lqy, lqz, lqw, lv, lg = hand(hl)
    local rl, rqx, rqy, rqz, rqw, rv, rg = hand(hr)

    local flags = 0
    if lg > 0.5 then flags = flags | HAND_GRIP end
    if rg > 0.5 then flags = flags | RIGHT_GRIP end
    -- Guard: both hands raised in front of the face.
    local function nearFace(p)
        local dx, dy, dz = p.X - head.X, p.Y - head.Y, p.Z - head.Z
        return dx * dx + dy * dy + dz * dz < 35 * 35 and p.Z > head.Z - 30
    end
    if nearFace(ll) and nearFace(rl) then flags = flags | BLOCKING end

    local f = string.format
    local line = f("P %.1f %.1f %.1f %.1f %.1f %.1f %.1f %.4f %.4f %.4f %.4f %.1f %.1f %.1f %.4f %.4f %.4f %.4f %.1f %.1f %.1f %.4f %.4f %.4f %.4f %.0f %.0f %.0f %.0f %.0f %.0f %d",
        root.X, root.Y, root.Z, hrot.Yaw,
        head.X, head.Y, head.Z, hx, hy, hz, hw,
        ll.X, ll.Y, ll.Z, lqx, lqy, lqz, lqw,
        rl.X, rl.Y, rl.Z, rqx, rqy, rqz, rqw,
        lv.X, lv.Y, lv.Z, rv.X, rv.Y, rv.Z, flags)
    return line, {
        root = root, head = head, yaw = hrot.Yaw,
        lhand = ll, rhand = rl, lvel = lv, rvel = rv, flags = flags,
    }
end

-- Decode the sidecar's pose array (same field order) into a table.
function M.decode(p)
    return {
        root = { X = p[1], Y = p[2], Z = p[3] }, yaw = p[4],
        head = { X = p[5], Y = p[6], Z = p[7] }, headq = { p[8], p[9], p[10], p[11] },
        lhand = { X = p[12], Y = p[13], Z = p[14] }, lq = { p[15], p[16], p[17], p[18] },
        rhand = { X = p[19], Y = p[20], Z = p[21] }, rq = { p[22], p[23], p[24], p[25] },
        lvel = { X = p[26], Y = p[27], Z = p[28] }, rvel = { X = p[29], Y = p[30], Z = p[31] },
        flags = p[32] or 0,
    }
end

return M
