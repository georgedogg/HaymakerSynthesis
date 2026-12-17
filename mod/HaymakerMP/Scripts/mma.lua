-- MMA mode on the player's side. The host runs the rules (rounds, judges, queue);
-- this shows the fight on screen, moves you to your corner when a fight or round starts,
-- and switches the game's own AI fighters off while you're in an MMA server (if the host chose that).
local ue = require("ue")
local net = require("net")
local combat = require("combat")
local M = {}

local PHASE = { [0] = "waiting", "intro", "fighting", "break", "result" }
local CORNER_OFFSET = 150     -- cm from the map's spawn point along X: red at -X, blue at +X

local banner, bannerText = nil, ""
local lastPhase, lastRound, phaseSeenAt = nil, nil, 0

local function nameOf(id)
    if id == nil or id == 255 then return "?" end
    if id == net.localId then return "You" end
    local sc = net.scores[id]
    if sc then return sc.name end
    local rp = net.remotes[id]
    return rp and rp.name or ("#" .. id)
end

local function clock(secs)
    secs = math.max(0, secs or 0)
    return string.format("%d:%02d", math.floor(secs / 60), secs % 60)
end

local function placeInLine(m)
    for i, id in ipairs(m.queue or {}) do if id == net.localId then return i end end
    return nil
end

-- ------------------------------------------------------------------ corners

function M.onTeleport(t)
    local id, corner = tonumber(t[3]), tonumber(t[4])
    if id ~= net.localId or net.gameMode ~= 1 then return end
    local sp = combat.spawnPoint()
    local pawn = ue.pawn()
    if corner == 2 then ue.log("mma: you're waiting your turn") return end
    if not (sp and pawn) then ue.log("mma: can't move to corner (no spawn point / player yet)") return end
    local x = corner == 0 and -CORNER_OFFSET or CORNER_OFFSET
    local ok = pcall(function() pawn:TeleportVRPawn(ue.vec(sp.X + x, sp.Y, sp.Z)) end)
    ue.log(string.format("mma: moved to %s corner%s", corner == 0 and "red" or "blue", ok and "" or " (teleport failed)"))
end

-- ------------------------------------------------------------------ the game's AI fighters

-- The game keeps its fighter counts in the save (BP_PersistentSaveGame "Number of Enemies/Friends") and sets
-- them through BPO_Settings.SetNumberOfEnemies/Friends. We zero them while in an MMA server with AI off and put
-- the player's own values back afterwards (also after a crash: the originals are kept in ai_restore.txt).
local RESTORE = MOD_DIR .. "ai_restore.txt"
local saved = nil

local function settingsObj()
    local gi = ue.gi()
    if not ue.valid(gi) then return nil end
    local s = gi.Settings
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
    return nil
end

-- Returns true once there is nothing left to restore (call again until it does: the settings object may not exist yet).
function M.restoreAfterCrash()
    local fh = io.open(RESTORE, "r")
    if not fh then return true end
    local e, f = fh:read("n", "n")
    fh:close()
    if not (e and f) then os.remove(RESTORE) return true end
    if setCounts(e, f) then
        os.remove(RESTORE)
        ue.log(string.format("restored the game's fighter counts (%d enemies, %d friends) from an earlier session", e, f))
        return true
    end
    return false
end

function M.applyAi(wantOff)
    if wantOff and not saved then
        local e, f = readCounts()
        if not e then return end
        saved = { e, f }
        local fh = io.open(RESTORE, "w")
        if fh then fh:write(e, " ", f) fh:close() end
        local ok = setCounts(0, 0)
        ue.log(string.format("mma: game AI fighters off (was %d enemies, %d friends)%s", e, f, ok and "" or " - FAILED"))
    elseif not wantOff and saved then
        if setCounts(saved[1], saved[2]) then
            ue.log(string.format("mma: game AI fighters restored (%d enemies, %d friends)", saved[1], saved[2]))
            os.remove(RESTORE)
        end
        saved = nil
    end
end

-- ------------------------------------------------------------------ on-screen fight info

local function bannerFor(m)
    local red, blue = nameOf(m.red), nameOf(m.blue)
    local fighting = m.red == net.localId or m.blue == net.localId
    local since = os.clock() - phaseSeenAt
    if m.phase == 0 then
        return since < 4 and "MMA - waiting for an opponent" or ""
    elseif m.phase == 1 then
        return string.format("ROUND %d of %d\n%s  vs  %s\n%s", m.round, m.rounds, red, blue,
            fighting and ("FIGHT IN " .. math.max(1, m.secs)) or ("Starts in " .. math.max(1, m.secs)))
    elseif m.phase == 2 then
        if since < 1.5 and fighting then return "FIGHT!" end
        if not fighting then
            local n = placeInLine(m)
            return string.format("%s vs %s   R%d  %s%s", red, blue, m.round, clock(m.secs),
                n and string.format("\nYou're #%d in line", n - 2) or "")
        end
        return ""
    elseif m.phase == 3 then
        return string.format("END OF ROUND %d\n%s %d : %d %s\nNext round in %d", m.round, red, m.redRounds, m.blueRounds, blue, m.secs)
    elseif m.phase == 4 then
        return m.result
    end
    return ""
end

-- Wrist line while you're in the fight.
combat.extraHud = function()
    local m = net.match
    if net.gameMode ~= 1 or not m then return nil end
    if m.phase == 2 and (m.red == net.localId or m.blue == net.localId) then
        return string.format("R%d/%d  %s", m.round, m.rounds, clock(m.secs))
    end
    return nil
end

function M.tick(inSession)
    local m = inSession and net.gameMode == 1 and net.match or nil
    if m and (m.phase ~= lastPhase or m.round ~= lastRound) then
        phaseSeenAt = os.clock()
        ue.log(string.format("mma: %s round %d/%d  %s vs %s%s", PHASE[m.phase] or "?", m.round, m.rounds, nameOf(m.red), nameOf(m.blue),
            m.phase == 4 and ("  - " .. m.result) or ""))
        lastPhase, lastRound = m.phase, m.round
    end
    if not m then lastPhase, lastRound = nil, nil end
    local txt = m and bannerFor(m) or ""
    if txt == "" then
        if banner then ue.destroy(banner) banner = nil bannerText = "" end
        return
    end
    banner = (ue.valid(banner) and banner) or combat.textActor(6, { R = 255, G = 210, B = 60, A = 255 })
    if not banner then return end
    if txt ~= bannerText then
        bannerText = txt
        pcall(function() banner.TextRender:SetText(txt) end)   -- TextRenderComponent.SetText takes a plain string
    end
    combat.inFrontOfCamera(banner, 160, 35)
end

function M.reset()
    if banner then ue.destroy(banner) banner = nil bannerText = "" end
    lastPhase, lastRound = nil, nil
end

return M
