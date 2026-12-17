-- The top two pose bits index this fixed catalog. Never load paths supplied by peers.
local M = { selected = 1 }
local function asset(name) return "/Game/" .. name .. "." .. name end
M.list = {
    { label = "Street fighter", body = asset("SKM_Outfit02_Thin_Shared"),
      head = asset("SKM_Head_Thin_Latino") },
    { label = "MMA", body = asset("SKM_Enemy_Medium_MMA") },
    { label = "Tank top", body = asset("SKM_Outfit02_Medium_Shared_tanktop"),
      head = asset("SKM_Head_Medium_Black"), hair = asset("SKM_Hair_Medium_Black") .. "_Hair_Black01" },
    { label = "Suit", body = asset("SKM_Suit01_Full01"),
      head = asset("SKM_Head_Medium_Asian"), hair = asset("SKM_Hair_Medium_Asian") .. "_Hair_Asian" }
}
local path = MOD_DIR .. "fighter.txt"
local f = io.open(path, "r")
if f then
    local n = tonumber(f:read("l"))
    f:close()
    if M.list[n] then M.selected = math.tointeger(n) end
end
function M.cycle()
    M.selected = M.selected % #M.list + 1
    local out = io.open(path, "w")
    if out then out:write(tostring(M.selected)) out:close() end
end
function M.index(flags)
    local n = (flags >> 6) + 1
    return M.list[n] and n or 1
end
return M
