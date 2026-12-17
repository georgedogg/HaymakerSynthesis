-- PvP combat.
-- Attacker side: detect when a local fist, or a weapon held in a hand, reaches a remote avatar fast
-- enough and send a hit claim. The host re-validates it against its own pose history (position,
-- speed, cooldown, block) and broadcasts the result, so nothing here can deal damage by itself.
-- Victim side: apply authoritative damage through the game's own player damage function
-- (BP_VRPhysicsPawn_V2C "Player takes damage"), pin health to the host's value, and run the
-- knock-out -> death screen -> respawn cycle. Also draws the wrist health readout.
local ue = require("ue")
local net = require("net")
local avatars = require("avatars")
local items = require("items")
local M = {
    MinSpeed = 200,       -- cm/s, matches CombatConfig.MinDamageSpeed
    Reach = 7,            -- cm of tolerance around avatar colliders
    CooldownMs = 250,
    knockedOut = false,
    maxHealth = 100,
}

local last = {}           -- [targetId .. limb] = os.clock() of last claim
local function dist2(a, b) local x, y, z = a.X - b.X, a.Y - b.Y, a.Z - b.Z return x * x + y * y + z * z end
local function speed(v) return math.sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z) end

-- Closest point on segment ab to p.
local function closestOnSeg(p, a, b)
    local abx, aby, abz = b.X - a.X, b.Y - a.Y, b.Z - a.Z
    local t = ((p.X - a.X) * abx + (p.Y - a.Y) * aby + (p.Z - a.Z) * abz) / math.max(abx * abx + aby * aby + abz * abz, 1e-6)
    t = math.max(0, math.min(1, t))
    return { X = a.X + abx * t, Y = a.Y + aby * t, Z = a.Z + abz * t }
end

-- Closest points between segments p1-q1 and p2-q2 (returns point on the first segment, distance^2).
local function segSeg(p1, q1, p2, q2)
    local best, bestD = p1, math.huge
    for i = 0, 8 do                                   -- sampled: weapons are short, 9 samples = ~12 cm steps
        local t = i / 8
        local p = { X = p1.X + (q1.X - p1.X) * t, Y = p1.Y + (q1.Y - p1.Y) * t, Z = p1.Z + (q1.Z - p1.Z) * t }
        local c = closestOnSeg(p, p2, q2)
        local d = dist2(p, c)
        if d < bestD then best, bestD = p, d end
    end
    return best, bestD
end

local LIMB = { LeftHand = 0, RightHand = 1, Weapon = 5 }
local ZONE = { Head = 0, Torso = 1 }

local function claim(rp, limb, zone, point, vel, mass)
    local key = rp.id .. ":" .. limb
    local now = os.clock()
    if last[key] and (now - last[key]) * 1000 < M.CooldownMs then return end
    last[key] = now
    net.send(string.format("H %d %d %d %.1f %.1f %.1f %.0f %.0f %.0f %d %.2f",
        rp.id, limb, zone, point.X, point.Y, point.Z, vel.X, vel.Y, vel.Z, rp.time or 0, mass or 0))
    avatars.flash(rp.id)
end

-- Weapon far end, tracked per hand to get its real speed.
local tips = {}
local function weaponSegment(handProp, handPos)
    local w = items.heldWeapon(handProp)
    if not w then tips[handProp] = nil return nil end
    local origin, extent = {}, {}
    local ok = pcall(function() w:GetActorBounds(true, origin, extent, false) end)
    if not ok or not origin.X then
        local o = w:K2_GetActorLocation()
        origin, extent = o, { X = 15, Y = 15, Z = 15 }
    end
    -- The far end lies past the bounds centre, on the line from the gripping hand.
    local dx, dy, dz = origin.X - handPos.X, origin.Y - handPos.Y, origin.Z - handPos.Z
    local d = math.sqrt(dx * dx + dy * dy + dz * dz)
    local half = math.sqrt(extent.X ^ 2 + extent.Y ^ 2 + extent.Z ^ 2)
    local len = math.min(d + half, 120)
    if d < 1 then d = 1 end
    local tip = { X = handPos.X + dx / d * len, Y = handPos.Y + dy / d * len, Z = handPos.Z + dz / d * len }
    local now = os.clock()
    local prev = tips[handProp]
    local vel = { X = 0, Y = 0, Z = 0 }
    if prev and now > prev.t and now - prev.t < 0.08 then
        local dt = now - prev.t
        vel = { X = (tip.X - prev.p.X) / dt, Y = (tip.Y - prev.p.Y) / dt, Z = (tip.Z - prev.p.Z) / dt }
    end
    tips[handProp] = { p = tip, t = now }
    local mass = 1
    pcall(function() mass = math.max(0.3, math.min(4, w["total mass"] or 1)) end)
    return tip, vel, mass
end

-- me: local pose table from pose.read(); called every tick while in a session on the same map.
function M.detect(me)
    if M.knockedOut or not next(net.remotes) then return end
    local weapons = {
        { prop = "HandLeft", hand = me.lhand, prev = me.prevL, hvel = me.lvel },
        { prop = "HandRight", hand = me.rhand, prev = me.prevR, hvel = me.rvel },
    }
    for _, w in ipairs(weapons) do w.tip, w.tvel, w.mass = weaponSegment(w.prop, w.hand) end

    for _, rp in pairs(net.remotes) do
        local av = avatars.list[rp.id]
        if av and not av.ragdoll and av.torsoCenter and rp.posture ~= 4 then
            local headPos = { X = rp.pose[5], Y = rp.pose[6], Z = rp.pose[7] }
            local tc = av.torsoCenter
            local top = { X = tc.X, Y = tc.Y, Z = tc.Z + avatars.TORSO_H / 2 }
            local bot = { X = tc.X, Y = tc.Y, Z = tc.Z - avatars.TORSO_H / 2 }
            local rh, rt = avatars.HEAD_R + M.Reach, avatars.TORSO_R + M.Reach
            for i, w in ipairs(weapons) do
                if w.tip then
                    -- Held weapon: test its whole length against head and torso.
                    if speed(w.tvel) >= M.MinSpeed and speed(w.hvel) * 2.4 >= M.MinSpeed then
                        local cap = math.min(speed(w.tvel), speed(w.hvel) * 2.4, 2400)
                        local s = speed(w.tvel)
                        local v = { X = w.tvel.X / s * cap, Y = w.tvel.Y / s * cap, Z = w.tvel.Z / s * cap }
                        local pHead, dHead = segSeg(w.hand, w.tip, headPos, headPos)
                        if dHead <= rh * rh then
                            claim(rp, LIMB.Weapon, ZONE.Head, pHead, v, w.mass)
                        else
                            local pT, dT = segSeg(w.hand, w.tip, top, bot)
                            if dT <= rt * rt then claim(rp, LIMB.Weapon, ZONE.Torso, pT, v, w.mass) end
                        end
                    end
                elseif speed(w.hvel) >= M.MinSpeed then
                    local limb = i == 1 and LIMB.LeftHand or LIMB.RightHand
                    local start = w.prev or w.hand
                    local point = closestOnSeg(headPos, start, w.hand)
                    if dist2(point, headPos) <= rh * rh then
                        claim(rp, limb, ZONE.Head, point, w.hvel)
                    else
                        local hit, distance = segSeg(start, w.hand, top, bot)
                        if distance <= rt * rt then claim(rp, limb, ZONE.Torso, hit, w.hvel) end
                    end
                end
            end
        end
    end
end

-- ------------------------------------------------------------------ names / feed

local function nameOf(id)
    if id == net.localId then return "You" end
    if id == 255 then return "An enemy" end
    local s = net.scores[id]
    if s then return s.name end
    local rp = net.remotes[id]
    return rp and rp.name or ("Player " .. tostring(id))
end

M.onKill = nil   -- set by main: function(text)

-- Authoritative damage event: E DMG attacker target limb zone dmg newhp ix iy iz px py pz blocked ko stun
function M.onDamage(t)
    local attacker, target = tonumber(t[3]), tonumber(t[4])
    local limb, zone, dmg, newHp = tonumber(t[5]), tonumber(t[6]), tonumber(t[7]), tonumber(t[8])
    local imp = { X = tonumber(t[9]), Y = tonumber(t[10]), Z = tonumber(t[11]) }
    local blocked, ko, stun = t[15] == "1", t[16] == "1", tonumber(t[17])
    if ko and M.onKill then
        M.onKill(string.format("%s knocked out %s%s", nameOf(attacker), target == net.localId and "you" or nameOf(target),
            limb == 5 and " with a weapon" or ""))
    end
    if target ~= net.localId then
        avatars.flash(target)
        return
    end
    local pawn = ue.pawn()
    if not pawn then return end
    local bone = zone == 0 and "head" or (zone == 1 and "spine_03" or "upperarm_r")
    -- The game's handler subtracts dmg from the pawn's current health; on a knock-out hit that would reach 0 and start
    -- the game's own death flow. Raise it first so the handler lands on (about) the host's value, never on 0.
    pcall(function() pawn:SetHealth(math.max(newHp, 1) + dmg) end)
    local ok, err = pcall(function()
        -- The game's own handler: screen flash, hit sounds, low-health effects.
        pawn["Player takes damage"](pawn, dmg, nil, FName(bone), imp, "HaymakerMP")
    end)
    if not ok then ue.log("Player takes damage failed: " .. tostring(err)) end
    ue.log(string.format("took %.1f damage from %s (%s%s), health %.1f", dmg, nameOf(attacker),
        zone == 0 and "head" or "body", blocked and ", blocked" or "", newHp))
    M.health = newHp
    -- Host value wins. The game's own death flow would load its death level and drop us out of
    -- the session, so local health stays above zero and we run our own knock-out instead.
    pcall(function() pawn:SetHealth(math.max(newHp, 1)) end)
    if ko then M.knockout(attacker) end
end

-- ------------------------------------------------------------------ death screen

local deathText = nil
local deathShown = nil          -- text currently on deathText (SetText only when it changes)
local respawnAt = 0
local spawnPoint = nil

-- Remember where we stood when the map finished loading: respawns go back there.
function M.setSpawnPoint(p) spawnPoint = p end
function M.hasSpawnPoint() return spawnPoint ~= nil end
function M.spawnPoint() return spawnPoint end

local function textActor(size, color)
    local a = ue.spawn(ue.find("/Script/Engine.TextRenderActor"), ue.vec(0, 0, -100000))
    if a then
        pcall(function()
            local t = a.TextRender
            t:SetHorizontalAlignment(1)
            t:SetWorldSize(size)
            t:SetTextRenderColor(color)
        end)
    end
    return a
end

local function inFrontOfCamera(a, dist, dz)
    local pawn = ue.pawn()
    if not (pawn and ue.valid(a)) then return end
    pcall(function()
        local cam = pawn.VRCameraComponent
        local h, r = cam:K2_GetComponentLocation(), cam:K2_GetComponentRotation()
        local y = math.rad(r.Yaw)
        a:K2_SetActorLocationAndRotation(ue.vec(h.X + math.cos(y) * dist, h.Y + math.sin(y) * dist, h.Z + dz),
            { Pitch = 0, Yaw = r.Yaw + 180, Roll = 0 }, false, {}, true)
    end)
end

function M.knockout(attacker)
    if M.knockedOut then return end
    M.knockedOut = true
    M.killedBy = attacker and nameOf(attacker) or nil
    respawnAt = os.clock() + (net.respawnSeconds or 5)
    ue.log("knocked out" .. (M.killedBy and (" by " .. M.killedBy) or ""))
    pcall(function()
        local cm = ue.pc().PlayerCameraManager
        cm:StartCameraFade(0, 0.8, 0.5, { R = 0.25, G = 0, B = 0, A = 1 }, false, true)
    end)
    local pawn = ue.pawn()
    if pawn then pcall(function() pawn:SetCombatantAlive(false) end) end   -- the game's bots stop targeting a downed player
    deathText = deathText or textActor(9, { R = 255, G = 230, B = 230, A = 255 })
    deathShown = nil
end

function M.respawn()
    local was = M.knockedOut
    M.knockedOut = false
    M.health = M.maxHealth
    ue.destroy(deathText) deathText = nil deathShown = nil
    local pawn = ue.pawn()
    pcall(function()
        local cm = ue.pc().PlayerCameraManager
        cm:StopCameraFade()
        cm:StartCameraFade(1, 0, 0.6, { R = 0, G = 0, B = 0, A = 1 }, false, false)
    end)
    if pawn then
        pcall(function() pawn:SetCombatantAlive(true) end)
        pcall(function() pawn:SetHealth(pawn.MaxHealth or M.maxHealth) end)
        if was and spawnPoint and net.gameMode ~= 1 then   -- MMA: the match puts fighters in their corners instead
            -- Spread players out so they don't respawn inside each other.
            local id = net.localId or 0
            local r = id == 0 and 0 or 70
            local p = ue.vec(spawnPoint.X + math.cos(id * 1.3) * r, spawnPoint.Y + math.sin(id * 1.3) * r, spawnPoint.Z)
            pcall(function() pawn:TeleportVRPawn(p) end)
        end
    end
    if was then ue.log("respawned") end
end

-- Player state change from the host. Posture 0 after a knock-out = respawned.
function M.onState(t)
    local id, hp, posture = tonumber(t[3]), tonumber(t[4]), tonumber(t[5])
    if id ~= net.localId then return end
    M.health = hp
    local pawn = ue.pawn()
    if pawn then pcall(function() pawn:SetHealth(math.max(hp, 1)) end) end
    if posture == 4 and not M.knockedOut then M.knockout(nil) end
    if posture == 0 and M.knockedOut then M.respawn() end
end

-- ------------------------------------------------------------------ wrist health readout

local hud = nil
local hudText = ""
M.step = function() end
function M.hudTick(me, show)
    if M.knockedOut and ue.valid(deathText) then
        local left = math.max(0, math.ceil(respawnAt - os.clock()))
        local by = M.killedBy and (" by " .. M.killedBy) or ""
        local txt = net.gameMode == 1 and ("KNOCKED OUT" .. by) or string.format("KNOCKED OUT%s\nRespawning in %d", by, left)
        if txt ~= deathShown then
            deathShown = txt
            pcall(function() deathText.TextRender:SetText(txt) end)
        end
        inFrontOfCamera(deathText, 80, -5)
    end
    if not show or not me then
        if hud then ue.destroy(hud) hud = nil hudText = "" end
        return
    end
    M.step("hud:spawn")
    hud = (ue.valid(hud) and hud) or textActor(3.2, { R = 255, G = 255, B = 255, A = 255 })
    if not hud then return end
    M.step("hud:text")
    local hp = math.floor((net.me and net.me.health or M.health or 100) + 0.5)
    local s = net.scores[net.localId]
    local txt = string.format("HP %d   K %d  D %d", hp, s and s.kills or 0, s and s.deaths or 0)
    if M.extraHud then local extra = M.extraHud() if extra and extra ~= "" then txt = txt .. "\n" .. extra end end
    pcall(function()
        if txt ~= hudText then
            hudText = txt
            hud.TextRender:SetText(txt)
            local f = math.max(0, math.min(1, hp / M.maxHealth))
            M.step("hud:color")
            hud.TextRender:SetTextRenderColor({ R = math.floor(255 * (1 - f) + 40 * f), G = math.floor(60 + 195 * f), B = 60, A = 255 })
        end
        M.step("hud:place")
        -- Floats just above the left wrist, facing the head.
        local h, w = me.head, me.lhand
        local yaw = math.deg(math.atan(h.Y - w.Y, h.X - w.X))
        hud:K2_SetActorLocationAndRotation(ue.vec(w.X, w.Y, w.Z + 9), { Pitch = 0, Yaw = yaw, Roll = 0 }, false, {}, true)
    end)
end

function M.reset()
    if M.knockedOut then M.respawn() end
    ue.destroy(hud) hud = nil hudText = ""
end

M.textActor = textActor
M.inFrontOfCamera = inFrontOfCamera
return M
