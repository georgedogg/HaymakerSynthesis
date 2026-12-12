-- Map control. Haymaker keeps /Game/LvBase as the persistent world and streams the playable map
-- in as a sublevel; BP_GameInstance "load map " (MapNames enum) runs the game's own transition.
-- Enum values were mapped at runtime by diag.scan_maps (see docs/TECHNICAL_REPORT.md).
local ue = require("ue")
local M = {}

-- id = streamed level package short name; enum = MapNames value passed to "load map ".
M.list = {
    -- Values decoded from BP_GameInstance's 22-way Select (soft World paths in enum order);
    -- 0 = LvHome confirmed in-game. Fight arenas first, then the other playable spaces.
    { id = "LvHotelLobby",   label = "Hotel Lobby",    enum = 20 },
    { id = "LvNightMarket",  label = "Night Market",   enum = 18 },
    { id = "LvSubway",       label = "Subway",         enum = 19 },
    { id = "Lv_Rooftop",     label = "Rooftop",        enum = 5 },
    { id = "LvHotelRoof",    label = "Hotel Roof",     enum = 21 },
    { id = "LvOctagon",      label = "Octagon",        enum = 15 },
    { id = "PunchClub",      label = "Punch Club",     enum = 16 },
    { id = "LvBrickArena",   label = "Brick Arena",    enum = 11 },
    { id = "LvStrippedBar",  label = "Bar",            enum = 13 },
    { id = "LvAlleyLinear",  label = "Alley",          enum = 7 },
    { id = "LvTKOElevator",  label = "Elevator",       enum = 6 },
    { id = "LvGymHolodeck",  label = "Gym",            enum = 1 },
    { id = "LvTrainingDojo", label = "Dojo",           enum = 2 },
    { id = "LvHome",         label = "Home",           enum = 0 },
}
M.byId = {}
for _, m in ipairs(M.list) do M.byId[m.id] = m end

-- Optional overrides discovered on this install (written by diag): Mods/HaymakerMP/maps.txt "id=enum".
local f = io.open(MOD_DIR .. "maps.txt", "r")
if f then
    for line in f:lines() do
        local id, n = line:match("^(%S+)%s*=%s*(%d+)")
        if id and M.byId[id] then M.byId[id].enum = tonumber(n) end
    end
    f:close()
end

function M.label(id) return (M.byId[id] and M.byId[id].label) or id or "?" end

-- Names of streamed levels that are loaded and visible right now.
function M.loadedLevels()
    local out = {}
    local w = ue.world()
    if not ue.valid(w) then return out end
    pcall(function()
        w.StreamingLevels:ForEach(function(_, e)
            local sl = e:get()
            if ue.valid(sl) and sl:IsLevelLoaded() and sl:IsLevelVisible() then
                local name = sl:GetWorldAssetPackageName():ToString():match("([^/]+)$")
                if name then name = name:gsub("_LevelInstance_%d+$", "") end
                if name then out[#out + 1] = name end
            end
        end)
    end)
    return out
end

function M.current()
    for _, n in ipairs(M.loadedLevels()) do if M.byId[n] then return n end end
    return M.loadedLevels()[1]
end

function M.isLoaded(id)
    for _, n in ipairs(M.loadedLevels()) do if n == id then return true end end
    return false
end

function M.loading()
    local gi = ue.gi()
    local busy = false
    if ue.valid(gi) then pcall(function() busy = gi:IsLevelLoading() end) end
    return busy
end

local lastLoad = { id = nil, at = -1e9 }
function M.load(id)
    local m = M.byId[id]
    if not m or not m.enum then
        ue.log("map " .. tostring(id) .. " has no known MapNames value; load it from the game's menu")
        return false
    end
    if lastLoad.id == id and os.clock() - lastLoad.at < 30 then return false end   -- give the transition time
    lastLoad.id, lastLoad.at = id, os.clock()
    local gi = ue.gi()
    local ok, err = pcall(function() gi["load map "](gi, m.enum) end)
    ue.log("loading map " .. id .. " (MapNames " .. m.enum .. "): " .. (ok and "ok" or tostring(err)))
    return ok
end

return M
