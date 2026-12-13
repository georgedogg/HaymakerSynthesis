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
    -- The game streams the playable map through BP_GameInstance "streaming level" (LevelStreamingDynamic).
    pcall(function()
        local sl = ue.gi()["streaming level"]
        if ue.valid(sl) and sl:IsLevelLoaded() then
            local name = sl:GetWorldAssetPackageName():ToString():match("([^/]+)$")
            if name then out[#out + 1] = (name:gsub("_LevelInstance_%d+$", "")) end
        end
    end)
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

-- The game's own record of the map it's on: BP_GameInstance "Current Level" (MapNames byte), set by "load map ".
function M.currentEnum()
    local gi = ue.gi()
    if not ue.valid(gi) then return nil end
    local v
    pcall(function() v = gi["Current Level"] end)
    return type(v) == "number" and v or nil
end

function M.current()
    local e = M.currentEnum()
    if e then for _, m in ipairs(M.list) do if m.enum == e then return m.id end end end
    for _, n in ipairs(M.loadedLevels()) do if M.byId[n] then return n end end
    return nil
end

-- True when the game says it's on this map, or a streamed level with this name is loaded.
-- (Streamed level names carry suffixes like _LevelInstance_1, so match by containment.)
function M.isLoaded(id)
    local m = M.byId[id]
    local e = M.currentEnum()
    if m and e ~= nil and e == m.enum then return true end
    local want = id:lower()
    for _, n in ipairs(M.loadedLevels()) do if n:lower():find(want, 1, true) then return true end end
    return false
end

function M.loading()
    local gi = ue.gi()
    local busy = false
    if ue.valid(gi) then pcall(function() busy = gi:IsLevelLoading() end) end
    return busy
end

-- Loading resets the player, so never loop: at most MAX_TRIES requests per map change, 45 s apart,
-- and none while the game says it's already on that map.
local MAX_TRIES = 2
local lastLoad = { id = nil, at = -1e9, tries = 0 }
function M.gaveUp(id) return lastLoad.id == id and lastLoad.tries >= MAX_TRIES end
function M.resetTries() lastLoad.id, lastLoad.tries = nil, 0 end
function M.load(id)
    local m = M.byId[id]
    if not m or not m.enum then
        ue.log("map " .. tostring(id) .. " has no known MapNames value; load it from the game's menu")
        return false
    end
    if lastLoad.id ~= id then lastLoad.id, lastLoad.tries, lastLoad.at = id, 0, -1e9 end
    if lastLoad.tries >= MAX_TRIES or os.clock() - lastLoad.at < 45 then return false end
    lastLoad.tries, lastLoad.at = lastLoad.tries + 1, os.clock()
    if lastLoad.tries == MAX_TRIES then
        ue.log(string.format("map %s still not detected after loading it; not reloading again (game reports MapNames %s, levels [%s])",
            id, tostring(M.currentEnum()), table.concat(M.loadedLevels(), ",")))
    end
    local gi = ue.gi()
    local ok, err = pcall(function() gi["load map "](gi, m.enum) end)
    ue.log("loading map " .. id .. " (MapNames " .. m.enum .. "): " .. (ok and "ok" or tostring(err)))
    return ok
end

return M
