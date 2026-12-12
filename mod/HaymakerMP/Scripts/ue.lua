-- Thin helpers over the UE4SS Lua API used by every HaymakerMP module.
local UEHelpers = require("UEHelpers")
local M = {}

M.log = function(msg) print("[HaymakerMP] " .. tostring(msg) .. "\n") end

function M.valid(o)
    return o ~= nil and o.IsValid ~= nil and o:IsValid()
end

local cache = {}
-- Find a loaded UObject by full path, loading the asset if needed (game thread only).
function M.find(path, load)
    local o = cache[path]
    if M.valid(o) then return o end
    o = StaticFindObject(path)
    if not M.valid(o) and load ~= false then
        local pkg = path:match("^(.-)%.") or path
        pcall(LoadAsset, pkg)
        o = StaticFindObject(path)
    end
    if M.valid(o) then cache[path] = o return o end
    return nil
end

function M.statics() return UEHelpers.GetGameplayStatics() end
function M.math() return UEHelpers.GetKismetMathLibrary() end
function M.world() return UEHelpers.GetWorld() end
function M.pc() return UEHelpers.GetPlayerController() end
function M.gi() return UEHelpers.GetGameInstance() end

function M.pawn()
    local pc = M.pc()
    if not M.valid(pc) then return nil end
    local p = pc.Pawn
    if M.valid(p) then return p end
    return nil
end

function M.vec(x, y, z) return { X = x, Y = y, Z = z } end
function M.v3(v) return v.X, v.Y, v.Z end

-- FRotator (degrees, UE order) -> quaternion (x, y, z, w), matching FRotator::Quaternion().
function M.rot2quat(r)
    local d = math.pi / 360
    local sp, cp = math.sin(r.Pitch * d), math.cos(r.Pitch * d)
    local sy, cy = math.sin(r.Yaw * d), math.cos(r.Yaw * d)
    local sr, cr = math.sin(r.Roll * d), math.cos(r.Roll * d)
    return cr * sp * sy - sr * cp * cy,
          -cr * sp * cy - sr * cp * sy,
           cr * cp * sy - sr * sp * cy,
           cr * cp * cy + sr * sp * sy
end

-- quaternion -> FRotator table (degrees), matching FQuat::Rotator().
function M.quat2rot(x, y, z, w)
    local singularity = z * x - w * y
    local yaw = math.deg(math.atan(2 * (w * z + x * y), 1 - 2 * (y * y + z * z)))
    local pitch, roll
    if singularity < -0.4999995 then
        pitch = -90
        roll = -yaw - 2 * math.deg(math.atan(x, w))
    elseif singularity > 0.4999995 then
        pitch = 90
        roll = yaw - 2 * math.deg(math.atan(x, w))
    else
        pitch = math.deg(math.asin(2 * singularity))
        roll = math.deg(math.atan(-2 * (w * x + y * z), 1 - 2 * (x * x + y * y)))
    end
    return { Pitch = pitch, Yaw = yaw, Roll = roll }
end

-- Spawn an actor of class `cls` (UClass) at location/rotation. Returns the actor or nil.
function M.spawn(cls, loc, rot, scale)
    local gs = M.statics()
    local world = M.world()
    if not (M.valid(gs) and M.valid(world) and M.valid(cls)) then return nil end
    local qx, qy, qz, qw = M.rot2quat(rot or { Pitch = 0, Yaw = 0, Roll = 0 })
    local xf = {
        Rotation = { X = qx, Y = qy, Z = qz, W = qw },
        Translation = loc,
        Scale3D = scale or { X = 1, Y = 1, Z = 1 },
    }
    -- ESpawnActorCollisionHandlingMethod::AlwaysSpawn = 1
    local actor = gs:BeginDeferredActorSpawnFromClass(world, cls, xf, 1, nil)
    if not M.valid(actor) then return nil end
    gs:FinishSpawningActor(actor, xf)
    return actor
end

function M.destroy(a)
    if M.valid(a) then pcall(function() a:K2_DestroyActor() end) end
end

M.FText = function(s) return FText(s) end

return M
